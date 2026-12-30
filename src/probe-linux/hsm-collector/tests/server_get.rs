//! The host's own requests to the collector's server (#2040, part L3): `server_get`, the extra
//! request headers and the directive handler, through the real libcurl transport against a
//! loopback stub (plaintext, as in `hsm-linux-probe/tests/fake_server.rs`).

#![cfg(target_os = "linux")]

use std::io::{Read, Write};
use std::net::{TcpListener, TcpStream};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use hsm_collector::{Collector, CollectorOptions, SensorOptions};

const ACCESS_KEY: &str = "server-get-test-access-key";

/// (status, extra header lines, body) for a request path.
type Responder = dyn Fn(&str) -> Option<(u16, String, Vec<u8>)> + Send + Sync;

/// A loopback HTTP stub: one request per connection; a path the responder declines is held open
/// without an answer (a server that hangs) until the stub stops.
struct Stub {
    port: u16,
    requests: Arc<Mutex<Vec<(String, String)>>>,
    stop: Arc<AtomicBool>,
    worker: Option<std::thread::JoinHandle<()>>,
}

impl Stub {
    fn start(responder: Box<Responder>) -> Stub {
        let listener = TcpListener::bind("127.0.0.1:0").expect("bind loopback");
        let port = listener.local_addr().unwrap().port();
        listener.set_nonblocking(true).unwrap();
        let requests = Arc::new(Mutex::new(Vec::new()));
        let stop = Arc::new(AtomicBool::new(false));
        let (seen, stopped) = (Arc::clone(&requests), Arc::clone(&stop));
        let worker = std::thread::spawn(move || {
            let mut held = Vec::new();
            while !stopped.load(Ordering::SeqCst) {
                match listener.accept() {
                    Ok((stream, _)) => {
                        if let Some(stream) = serve(stream, &*responder, &seen) {
                            held.push(stream);
                        }
                    }
                    Err(error) if error.kind() == std::io::ErrorKind::WouldBlock => {
                        std::thread::sleep(Duration::from_millis(5));
                    }
                    Err(_) => break,
                }
            }
        });
        Stub {
            port,
            requests,
            stop,
            worker: Some(worker),
        }
    }

    fn requests(&self, path: &str) -> Vec<(String, String)> {
        self.requests
            .lock()
            .unwrap()
            .iter()
            .filter(|(p, _)| p.contains(path))
            .cloned()
            .collect()
    }
}

impl Drop for Stub {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::SeqCst);
        if let Some(worker) = self.worker.take() {
            let _ = worker.join();
        }
    }
}

/// Reads one request; answers it, or hands the stream back to be held without an answer.
fn serve(
    mut stream: TcpStream,
    responder: &Responder,
    seen: &Mutex<Vec<(String, String)>>,
) -> Option<TcpStream> {
    stream.set_nonblocking(false).ok()?;
    stream.set_read_timeout(Some(Duration::from_secs(5))).ok()?;
    let mut raw = Vec::new();
    let mut buffer = [0u8; 4096];
    let (head, body_start) = loop {
        let read = stream.read(&mut buffer).ok()?;
        if read == 0 {
            return None;
        }
        raw.extend_from_slice(&buffer[..read]);
        if let Some(end) = raw.windows(4).position(|w| w == b"\r\n\r\n") {
            break (String::from_utf8_lossy(&raw[..end]).to_string(), end + 4);
        }
    };
    let length: usize = head
        .lines()
        .find_map(|line| {
            let (name, value) = line.split_once(':')?;
            name.eq_ignore_ascii_case("content-length")
                .then(|| value.trim().parse().ok())?
        })
        .unwrap_or(0);
    while raw.len() < body_start + length {
        let read = stream.read(&mut buffer).ok()?;
        if read == 0 {
            break;
        }
        raw.extend_from_slice(&buffer[..read]);
    }
    let path = head.split(' ').nth(1).unwrap_or_default().to_string();
    seen.lock().unwrap().push((path.clone(), head));
    let Some((status, headers, body)) = responder(&path) else {
        return Some(stream);
    };
    let mut answer = format!(
        "HTTP/1.1 {status} X\r\nContent-Length: {}\r\nConnection: close\r\n{headers}\r\n",
        body.len()
    )
    .into_bytes();
    answer.extend_from_slice(&body);
    let _ = stream.write_all(&answer);
    None
}

fn collector(port: u16) -> Collector {
    let mut options = CollectorOptions::new(ACCESS_KEY, "http://127.0.0.1", port);
    options.allow_plaintext_transport = true;
    options.module = Some("ServerGetTest".into());
    options.package_collect_period = Some(Duration::from_millis(50));
    options.request_timeout = Some(Duration::from_secs(30));
    let collector = Collector::new(&options).expect("create collector");
    collector.use_http_transport().expect("http transport");
    collector
}

fn header<'h>(head: &'h str, name: &str) -> Option<&'h str> {
    head.lines().find_map(|line| {
        let (n, v) = line.split_once(':')?;
        n.trim().eq_ignore_ascii_case(name).then(|| v.trim())
    })
}

#[test]
fn a_get_carries_the_collectors_key_and_headers_and_returns_any_status() {
    let stub = Stub::start(Box::new(|path: &str| match path {
        "/api/agent/log-configuration?platform=linux" => {
            Some((200, String::new(), b"{\"version\":\"aa01\"}".to_vec()))
        }
        "/api/agent/refused" => Some((503, String::new(), b"no write login".to_vec())),
        "/api/agent/big" => Some((200, String::new(), vec![b'x'; 4096])),
        "/api/agent/hang" => None,
        _ => Some((200, String::new(), Vec::new())),
    }));
    let collector = collector(stub.port);
    collector
        .set_extra_request_header("X-Agent-Version", "0.17.0")
        .unwrap();
    collector
        .set_extra_request_header("X-Agent-Platform", "linux")
        .unwrap();
    let never = || false;

    let answer = collector
        .server_get(
            "/api/agent/log-configuration?platform=linux",
            1 << 20,
            &never,
        )
        .expect("a 200");
    assert_eq!(answer.status, 200);
    assert_eq!(answer.body, b"{\"version\":\"aa01\"}");
    let (_, head) = stub.requests("/api/agent/log-configuration").remove(0);
    assert!(head.starts_with("GET "), "{head}");
    assert_eq!(header(&head, "Key"), Some(ACCESS_KEY));
    assert_eq!(header(&head, "X-Agent-Version"), Some("0.17.0"));
    assert_eq!(header(&head, "X-Agent-Platform"), Some("linux"));

    let refused = collector
        .server_get("/api/agent/refused", 1 << 20, &never)
        .expect("a 503 is an answer");
    assert_eq!(
        (refused.status, refused.body.as_slice()),
        (503, &b"no write login"[..])
    );

    let error = collector
        .server_get("/api/agent/big", 1024, &never)
        .expect_err("over the limit");
    assert_eq!(
        error.code(),
        Some(hsm_collector_sys::HSM_RESULT_LIMIT_EXCEEDED)
    );
    assert!(
        error.to_string().contains("larger than 1024 bytes"),
        "{error}"
    );
    assert!(!error.to_string().contains(ACCESS_KEY));

    // A hung server: the cancel check ends the transfer long before the 30 s timeout.
    let started = Instant::now();
    let cancel = || started.elapsed() > Duration::from_millis(300);
    let error = collector
        .server_get("/api/agent/hang", 1024, &cancel)
        .expect_err("cancelled");
    assert!(started.elapsed() < Duration::from_secs(5), "{error}");

    // A panicking cancel check cancels; it never unwinds into C.
    let error = collector
        .server_get("/api/agent/hang", 1024, &|| panic!("check failed"))
        .expect_err("cancelled by the panic");
    assert!(error.code().is_some(), "{error}");

    // The path is validated before anything is sent.
    for bad in ["api/agent", "//host/x", "/a b", "/a\nb"] {
        assert!(collector.server_get(bad, 1024, &never).is_err(), "{bad:?}");
    }
}

#[test]
fn directives_in_a_data_answer_reach_the_handler() {
    let stub = Stub::start(Box::new(|path: &str| {
        if path.contains("/list") {
            Some((
                200,
                "X-Hsm-Directive: log-configuration:aa01\r\nX-Hsm-Directive: sensor-enable:module\r\n"
                    .into(),
                Vec::new(),
            ))
        } else {
            Some((200, String::new(), Vec::new()))
        }
    }));
    let collector = collector(stub.port);
    collector
        .set_extra_request_header("X-Agent-Version", "0.17.0")
        .unwrap();
    let seen = Arc::new(Mutex::new(Vec::<(String, String)>::new()));
    let sink = Arc::clone(&seen);
    collector
        .set_directive_handler(move |verb, payload| {
            sink.lock()
                .unwrap()
                .push((verb.to_string(), payload.to_string()));
        })
        .unwrap();
    let load = collector
        .double_sensor("Load", &SensorOptions::default())
        .unwrap();
    collector.start().unwrap();
    load.add(1.5).unwrap();
    let deadline = Instant::now() + Duration::from_secs(20);
    while seen.lock().unwrap().len() < 2 && Instant::now() < deadline {
        std::thread::sleep(Duration::from_millis(20));
    }
    collector.stop().unwrap();
    let seen = seen.lock().unwrap().clone();
    assert!(
        seen.contains(&("log-configuration".into(), "aa01".into())),
        "{seen:?}"
    );
    assert!(
        seen.contains(&("sensor-enable".into(), "module".into())),
        "{seen:?}"
    );
    let (_, head) = stub.requests("/list").remove(0);
    assert_eq!(header(&head, "X-Agent-Version"), Some("0.17.0"));
}
