#!/usr/bin/env bash
# Runs scripts/ask-secret.sh against a server of its own and checks what it answers and what it
# leaves (#2027).
#
# The helper is started the way an agent starts it, the value piped to it (--stdin), against an
# HTTP server on this machine that plays the HSM server and Telegram. Every run is checked for its
# exit code, its answer, the file it leaves (content and access) and what reached the server, and
# no answer may hold the value. What needs a person at a keyboard (the hidden input) is not covered.
#
# Needs: bash 3.2, curl, cmp, python 3 (the server of the test).

set -uo pipefail

# The folder of this file, without dirname: the test runs under bash 3.2 as well.
case "${BASH_SOURCE[0]}" in
  */*) helper_dir="${BASH_SOURCE[0]%/*}" ;;
  *) helper_dir='.' ;;
esac
helper="$(cd "$helper_dir" && pwd)/ask-secret.sh"
readonly helper

yes=0
no=1
checks=0
failures=0

confirm_that() {
  # $1 = what is checked, $2 = 0 when it holds, anything else when it does not, $3 = what is instead.
  checks=$((checks + 1))
  if [ "$2" -eq 0 ]; then
    echo "  ok    $1"
  else
    echo "  FAIL  $1: $3"
    failures=$((failures + 1))
  fi
}

# Whether the text ($1) holds every part that follows, as it is written.
has_all() {
  local text="$1" part
  shift
  for part in "$@"; do
    [[ "$text" == *"$part"* ]] || return 1
  done
  return 0
}

# Whether the text ($1) holds none of the parts that follow.
lacks_all() {
  local text="$1" part
  shift
  for part in "$@"; do
    [[ "$text" != *"$part"* ]] || return 1
  done
  return 0
}

mode_of() {
  stat -c '%a' "$1" 2> /dev/null || stat -f '%Lp' "$1" 2> /dev/null
}


if [ -z "${BASH_VERSION:-}" ]; then
  echo 'Run this with bash.'
  exit 1
fi
for needed in curl cmp; do
  if ! command -v "$needed" > /dev/null 2>&1; then
    echo "$needed is needed, and was not found."
    exit 1
  fi
done
python="$(command -v python3 || command -v python || true)"
if [ -z "$python" ]; then
  echo 'python 3 is needed for the server of the test, and was not found.'
  exit 1
fi
# Before a folder of the test stands in front of the PATH, with an ln and an mv of its own.
real_ln="$(command -v ln)"
real_mv="$(command -v mv)"

root="$(mktemp -d "${TMPDIR:-/tmp}/hsm-ask-secret-test.XXXXXX")"
# The repository is named as the file system knows it: the root of the test itself can lie behind
# a link (TMPDIR on macOS).
root_physical="$(cd -P "$root" && pwd -P)"
stderr_log="$root/stderr.log"
log="$root/requests.log"
server_pid=''
server_pid6=''
hsm6=''

# The servers are waited for as well: bash 3.2 would tell that they were terminated, with their
# whole command.
trap 'for process in "$server_pid" "$server_pid6"; do [ -n "$process" ] && kill "$process" 2> /dev/null && wait "$process" 2> /dev/null; done; rm -rf "$root"' EXIT

# The helper as an agent starts it, with one value piped to it. $1 = the value, the rest = the
# helper's arguments. Sets code, out and err.
run_with_value() {
  local value="$1"
  shift
  out="$(printf '%s\n' "$value" | "$BASH" "$helper" "$@" 2> "$stderr_log")"
  code=$?
  err="$(cat "$stderr_log")"
}

# The same with nothing to read on its standard input.
run_without_input() {
  out="$(printf '' | "$BASH" "$helper" "$@" 2> "$stderr_log")"
  code=$?
  err="$(cat "$stderr_log")"
}

# A run with a value, and what it must never do: say the value, or the part of it that is the
# secret.
run_with_secret() {
  local value="$1" secret
  shift
  run_with_value "$value" "$@"
  secret="$(printf '%s' "$value" | tr -d '[:space:]')"
  case "$secret" in
    [0-9]*:*) secret="${secret#*:}" ;;
    *.*) secret="${secret##*.}" ;;
  esac
  if [ "${#secret}" -ge 8 ]; then
    confirm_that "the answer holds no part of the value ($*)" "$(has_all "$out$err" "$secret" && echo "$no" || echo "$yes")" "it is in the answer: $out $err"
  fi
}

requests() {
  # What reached the server, one request per line.
  if [ -f "$log" ]; then
    cat "$log"
  fi
}

clear_requests() {
  rm -f "$log"
}

# What the helper leaves behind: the file with exactly the expected bytes, the user's alone, and
# nothing else next to it. $1 = the path, $2 = the content, without the line feed at its end.
confirm_saved_file() {
  if [ ! -e "$1" ]; then
    confirm_that "$1 is there" "$no" 'it is not'
    return 0
  fi
  confirm_that "$1 is there" "$yes" ''
  confirm_that 'its content is exact: one line, the line feed alone' "$(printf '%s\n' "$2" | cmp -s - "$1" && echo "$yes" || echo "$no")" "it is [$(head -c 200 "$1" | tr '\n' '|')]"
  confirm_that 'only the user can read it (mode 600)' "$([ "$(mode_of "$1")" = 600 ] && echo "$yes" || echo "$no")" "the mode is $(mode_of "$1")"
  confirm_that 'nothing is left next to it' "$([ "$(ls -A "${1%/*}")" = "${1##*/}" ] && echo "$yes" || echo "$no")" "there are: $(ls -A "${1%/*}" | tr '\n' ' ')"
}

confirm_nothing_saved() {
  confirm_that "$1 is not there" "$([ -e "$1" ] && echo "$no" || echo "$yes")" 'it is'
}


echo "ask-secret.sh under $BASH ($BASH_VERSION)"

# --- The server -------------------------------------------------------------------------------------------------

# A port nothing listens on, and the port of the server.
closed_port="$("$python" -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')"
port="$("$python" -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')"

# Tokens of the shape the servers give: 77 characters for HSM, 46 for Telegram.
good_token="hsm_pat_v1_$(printf 'A%.0s' $(seq 22)).$(printf 'b%.0s' $(seq 43))"
forbidden_token="hsm_pat_v1_$(printf 'C%.0s' $(seq 22)).$(printf 'd%.0s' $(seq 43))"
other_token="hsm_pat_v1_$(printf 'E%.0s' $(seq 22)).$(printf 'f%.0s' $(seq 43))"
bot_good='1234567890:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsawQ'
bot_no_name='1234567890:AAAAa-bot-whose-user-name-is-missing'
bot_no_verdict='1234567890:AAAAan-answer-that-judges-no-token'
bot_busy='1234567890:AAAAa-bot-asked-about-too-often'
bot_down='1234567890:AAAAa-bot-while-telegram-is-down'
bot_gone='1234567890:AAAAa-bot-that-is-not-found'
bot_other='1234567890:AAAAanother-token-of-another-bot'
# Typed with a Russian keyboard layout, where the keys of abcdef give фисвуа and a digit and a
# colon stay the same (#2165). Nothing shows it, for the value is typed hidden.
token_in_russian="$(printf 'фисвуа%.0s' $(seq 13))"
bot_in_russian="1234567890:$(printf 'Фисвуа%.0s' $(seq 6))"
# Their check makes a file, or a link to a folder, stand at the path the helper will save to: a
# second run that saved first, while this one waited for the value.
appearing_token="hsm_pat_v1_$(printf 'G%.0s' $(seq 22)).$(printf 'h%.0s' $(seq 43))"
link_token="hsm_pat_v1_$(printf 'I%.0s' $(seq 22)).$(printf 'j%.0s' $(seq 43))"
# Their check turns a link of the way elsewhere: into a repository, while the value is typed.
switching_token="hsm_pat_v1_$(printf 'K%.0s' $(seq 22)).$(printf 'l%.0s' $(seq 43))"
switch_link="$root/switch"
switch_file="$root/switch/hsm-auth.header"
switch_to="$root/dotfiles/notes"

# The servers are started after these folders are there.
meanwhile_folder="$root/meanwhile"
decoy="$root/decoy"
mkdir -p "$meanwhile_folder" "$decoy"
meanwhile_file="$meanwhile_folder/hsm-auth.header"

# The server of the test, in the background. $1 = the address it listens on: 127.0.0.1, or ::1.
# The python process takes the place of the job's shell, so that $! is its own process, the one
# that is stopped at the end.
server_of_the_test() {
  exec "$python" - "$1" "$port" "$log" "$good_token" "$forbidden_token" "$bot_good" "$bot_no_name" "$bot_no_verdict" "$bot_busy" "$bot_down" "$bot_gone" "$appearing_token" "$link_token" "$meanwhile_file" "$decoy" "$switching_token" "$switch_link" "$switch_to" <<'PY'
import http.server
import os
import socket
import sys

host, port, log, good, forbidden, bot_good, bot_no_name, bot_no_verdict, bot_busy, bot_down, bot_gone, appearing, linking, meanwhile, decoy, switching, switch_link, switch_to = sys.argv[1:19]


class Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_GET(self):
        authorization = self.headers.get('Authorization')
        with open(log, 'a', encoding='utf-8') as requests:
            requests.write('GET %s [%s]\n' % (self.path, authorization or ''))
        status, body, location = 404, '', None
        if self.path == '/api/v1/products':
            if authorization == 'Bearer ' + good:
                status, body = 200, '[]'
            elif authorization == 'Bearer ' + forbidden:
                status, body = 403, '{"error":"forbidden"}'
            elif authorization == 'Bearer ' + appearing:
                # A second run that saved first: the file is there by the time this one saves.
                with open(meanwhile, 'w', encoding='utf-8') as made:
                    made.write('the file of another run\n')
                status, body = 200, '[]'
            elif authorization == 'Bearer ' + linking:
                # A link to a folder stands at the path by the time this one saves.
                if os.path.lexists(meanwhile):
                    os.unlink(meanwhile)
                os.symlink(decoy, meanwhile)
                status, body = 200, '[]'
            elif authorization == 'Bearer ' + switching:
                # A link of the way is turned elsewhere while the value is typed: into a repository.
                if os.path.lexists(switch_link):
                    os.unlink(switch_link)
                os.symlink(switch_to, switch_link)
                status, body = 200, '[]'
            else:
                status, body = 401, '{"error":"A valid bearer token is required."}'
        elif self.path == '/elsewhere/api/v1/products':
            # A redirect to the right place: the helper must not follow it with the token.
            status, location = 302, '/api/v1/products'
        elif self.path == '/broken/api/v1/products':
            status, body = 500, '{"error":"boom"}'
        elif self.path.startswith('/bot') and self.path.endswith('/getMe'):
            token = self.path[len('/bot'):-len('/getMe')]
            if token == bot_good:
                status, body = 200, '{"ok":true,"result":{"id":4242,"is_bot":true,"first_name":"HSM test","username":"hsm_test_bot"}}'
            elif token == bot_no_name:
                status, body = 200, '{"ok":true,"result":{"id":1,"is_bot":true}}'
            elif token == bot_no_verdict:
                status, body = 200, '{"ok":false,"error_code":401}'
            elif token == bot_busy:
                # Telegram asks to wait: the token was not judged.
                status, body = 429, '{"ok":false,"error_code":429,"description":"Too Many Requests: retry after 7","parameters":{"retry_after":7}}'
            elif token == bot_down:
                status, body = 503, '{"ok":false,"error_code":503,"description":"Internal Server Error"}'
            elif token == bot_gone:
                status, body = 404, '{"ok":false,"error_code":404,"description":"Not Found"}'
            else:
                status, body = 401, '{"ok":false,"error_code":401,"description":"Unauthorized"}'
        data = body.encode('utf-8')
        self.send_response(status)
        if location:
            self.send_header('Location', location)
        self.send_header('Content-Type', 'application/json')
        self.send_header('Content-Length', str(len(data)))
        self.end_headers()
        if data:
            self.wfile.write(data)


class Server(http.server.HTTPServer):
    address_family = socket.AF_INET6 if ':' in host else socket.AF_INET


Server((host, int(port)), Handler).serve_forever()
PY
}
server_of_the_test 127.0.0.1 &
server_pid=$!

# ::1 as well, where this machine has it: the same port.
if "$python" -c 'import socket, sys; socket.socket(socket.AF_INET6).bind(("::1", int(sys.argv[1])))' "$port" 2> /dev/null; then
  server_of_the_test ::1 &
  server_pid6=$!
  hsm6="http://[::1]:$port"
fi

hsm="http://127.0.0.1:$port"
ready="$no"
for attempt in $(seq 15); do
  if curl -s -o /dev/null "$hsm/" && { [ -z "$hsm6" ] || curl -s -o /dev/null "$hsm6/"; }; then
    ready="$yes"
    break
  fi
  sleep 1
done
if [ "$ready" != "$yes" ]; then
  if curl -s -o /dev/null "$hsm/"; then
    # Only the one on ::1 did not start: no request goes through it then.
    kill "$server_pid6" 2> /dev/null
    server_pid6=''
    hsm6=''
  else
    echo "The server of the test did not start."
    exit 1
  fi
fi

file="$root/token/hsm-auth.header"
bot_file="$root/bot/telegram-bot.json"
bot_other_file="$root/bot/other.json"
export HSM_ASK_SECRET_TELEGRAM_API="$hsm"

# --- Wrong use --------------------------------------------------------------------------------------------------

echo
echo 'Wrong use'

run_without_input
confirm_that 'no kind: exit 1, and how to use it' "$([ "$code" -eq 1 ] && has_all "$out" 'Pass the kind, token or bot-token' && echo "$yes" || echo "$no")" "exit $code: $out"

run_without_input token
confirm_that 'kind token without a server: exit 1' "$([ "$code" -eq 1 ] && has_all "$out" 'Kind token needs --server' && echo "$yes" || echo "$no")" "exit $code: $out"

run_without_input token --server http://hsm.example.com --dry-run
confirm_that 'plain http to another machine: exit 1, the token would travel in clear' "$([ "$code" -eq 1 ] && has_all "$out" 'Plain http:// is taken from localhost' && echo "$yes" || echo "$no")" "exit $code: $out"

run_without_input token --server 'http://[2001:db8::1]:8080' --out-file "$file" --dry-run
confirm_that 'plain http from another address of IPv6: exit 1, the token would travel in clear' "$([ "$code" -eq 1 ] && has_all "$out" 'Plain http:// is taken from localhost' && echo "$yes" || echo "$no")" "exit $code: $out"

# Plain http from ::1 is taken, as the help says.
run_without_input token --server 'http://[::1]:8080' --out-file "$file" --dry-run
confirm_that 'plain http from ::1: exit 0, taken as 127.0.0.1 is' "$([ "$code" -eq 0 ] && has_all "$out" 'Check with:  GET http://[::1]:8080/api/v1/products' && echo "$yes" || echo "$no")" "exit $code: $out"

# A name is the same in any case, as ask-secret.ps1 and the DNS read it.
run_without_input token --server 'http://LocalHost:8080' --out-file "$file" --dry-run
confirm_that 'plain http from localhost in another case: exit 0' "$([ "$code" -eq 0 ] && has_all "$out" 'Check with:  GET http://LocalHost:8080/api/v1/products' && echo "$yes" || echo "$no")" "exit $code: $out"

run_without_input token --server 'https://user:pw@hsm.example.com' --dry-run
confirm_that 'a password in the address: exit 1, and the password is not repeated' "$([ "$code" -eq 1 ] && has_all "$out" 'without a password' && lacks_all "$out" 'user:pw' && echo "$yes" || echo "$no")" "exit $code: $out"

run_without_input token --server 'https://hsm.example.com/a$b' --dry-run
confirm_that 'a character a shell would read, in the address: exit 1, and the address is not repeated' "$([ "$code" -eq 1 ] && has_all "$out" 'of letters, digits and -._~:/[] alone' && lacks_all "$out" 'a$b' && echo "$yes" || echo "$no")" "exit $code: $out"

run_without_input bot-token --server "$hsm" --dry-run
confirm_that 'kind bot-token with a server: exit 1' "$([ "$code" -eq 1 ] && has_all "$out" 'takes no --server' && echo "$yes" || echo "$no")" "exit $code: $out"

# --- A personal token -------------------------------------------------------------------------------------------

echo
echo 'A personal token'

clear_requests
run_with_secret "$good_token" token --server "$hsm" --out-file "$file" --stdin
confirm_that 'a token the server knows: exit 0' "$([ "$code" -eq 0 ] && echo "$yes" || echo "$no")" "exit $code: $out $err"
confirm_that 'it says the check accepted it and what was saved' "$(has_all "$out" 'accepted (HTTP 200)' "Saved $file: personal token, 77 characters" && echo "$yes" || echo "$no")" "$out"
confirm_that 'everything it says is on one stream: nothing on the error stream' "$([ -z "$err" ] && echo "$yes" || echo "$no")" "the error stream holds: $err"
confirm_that 'exactly one request reached the server, with the token as its bearer' "$([ "$(requests)" = "GET /api/v1/products [Bearer $good_token]" ] && echo "$yes" || echo "$no")" "the requests are: $(requests)"
confirm_saved_file "$file" "Authorization: Bearer $good_token"

rm -f "$file"
clear_requests
run_with_secret "  $good_token  " token --server "$hsm" --out-file "$file" --stdin
confirm_that 'spaces around the token are cut away: exit 0, the token alone is sent' "$([ "$code" -eq 0 ] && [ "$(requests)" = "GET /api/v1/products [Bearer $good_token]" ] && echo "$yes" || echo "$no")" "exit $code: $out; the requests are: $(requests)"
rm -f "$file"

# curl's own configuration file is not read: what is in it reaches neither the server nor the
# answer. (curl looks for .curlrc in CURL_HOME first.) Its url would be asked with the token.
mkdir -p "$root/curl-home"
printf 'url = "%s/from-the-curlrc"\ninsecure\nlocation\n' "$hsm" > "$root/curl-home/.curlrc"
clear_requests
CURL_HOME="$root/curl-home" run_with_secret "$good_token" token --server "$hsm" --out-file "$file" --stdin
confirm_that 'a .curlrc is not read: exit 0, and nothing of it reached the server' "$([ "$code" -eq 0 ] && [ "$(requests)" = "GET /api/v1/products [Bearer $good_token]" ] && echo "$yes" || echo "$no")" "exit $code: $out; the requests are: $(requests)"
confirm_saved_file "$file" "Authorization: Bearer $good_token"
rm -f "$file"

# A proxy of the environment does not take a token off this machine: to an address of this
# machine the request goes there directly, over plain http as here. The proxy named answers
# nothing.
clear_requests
http_proxy="http://127.0.0.1:$closed_port" HTTP_PROXY="http://127.0.0.1:$closed_port" ALL_PROXY="http://127.0.0.1:$closed_port" run_with_secret "$good_token" token --server "$hsm" --out-file "$file" --stdin
confirm_that 'a proxy in the environment: exit 0, and the token reached this machine alone' "$([ "$code" -eq 0 ] && [ "$(requests)" = "GET /api/v1/products [Bearer $good_token]" ] && echo "$yes" || echo "$no")" "exit $code: $out; the requests are: $(requests)"
confirm_saved_file "$file" "Authorization: Bearer $good_token"
rm -f "$file"

clear_requests
run_with_secret '   ' token --server "$hsm" --out-file "$file" --stdin
confirm_that 'spaces alone are nothing entered: exit 2, and nothing was sent' "$([ "$code" -eq 2 ] && has_all "$out" 'Nothing was entered.' && [ -z "$(requests)" ] && echo "$yes" || echo "$no")" "exit $code: $out; the requests are: $(requests)"

# Where the server listens on ::1 as well, the request goes through it.
if [ -n "$hsm6" ]; then
  clear_requests
  run_with_secret "$good_token" token --server "$hsm6" --out-file "$file" --stdin
  confirm_that 'plain http from ::1: exit 0, and one request reached the server' "$([ "$code" -eq 0 ] && [ "$(requests)" = "GET /api/v1/products [Bearer $good_token]" ] && echo "$yes" || echo "$no")" "exit $code: $out; the requests are: $(requests)"
  rm -f "$file"
  run_with_secret "$good_token" token --server "http://[::1]:$closed_port" --out-file "$file" --stdin
  confirm_that 'nothing answers on ::1: exit 4, and the address is said as it was given' "$([ "$code" -eq 4 ] && has_all "$out" "nothing answers at [::1]:$closed_port" && echo "$yes" || echo "$no")" "exit $code: $out"
else
  echo '  ..    the server cannot listen on [::1] from here: a request through it is not tried'
fi

run_with_secret "$other_token" token --server "$hsm" --out-file "$file" --stdin
confirm_that 'a token the server does not know: exit 3, and no file' "$([ "$code" -eq 3 ] && has_all "$out" 'did not accept the token (HTTP 401)' && echo "$yes" || echo "$no")" "exit $code: $out"
confirm_nothing_saved "$file"

run_with_secret "$forbidden_token" token --server "$hsm" --out-file "$file" --stdin
confirm_that 'a token without the management API: exit 3' "$([ "$code" -eq 3 ] && has_all "$out" 'HTTP 403' && echo "$yes" || echo "$no")" "exit $code: $out"
confirm_nothing_saved "$file"

run_with_secret "$good_token" token --server "$hsm/broken" --out-file "$file" --stdin
confirm_that 'a server error: exit 4, could not be checked, and no file' "$([ "$code" -eq 4 ] && has_all "$out" 'Could not check the token' 'HTTP 500' && echo "$yes" || echo "$no")" "exit $code: $out"
confirm_nothing_saved "$file"

run_with_secret "$good_token" token --server "$hsm/nothing" --out-file "$file" --stdin
confirm_that 'no HSM at the address: exit 4, and the question whether it is' "$([ "$code" -eq 4 ] && has_all "$out" 'Is that the address of the HSM server?' && echo "$yes" || echo "$no")" "exit $code: $out"

clear_requests
run_with_secret "$good_token" token --server "$hsm/elsewhere" --out-file "$file" --stdin
confirm_that 'a redirect: exit 4, and that the token stays here' "$([ "$code" -eq 4 ] && has_all "$out" 'sends elsewhere' 'the token is not sent after a redirect' && echo "$yes" || echo "$no")" "exit $code: $out"
confirm_that 'the token was not sent after the redirect: one request, to the address given' "$([ "$(requests)" = "GET /elsewhere/api/v1/products [Bearer $good_token]" ] && echo "$yes" || echo "$no")" "the requests are: $(requests)"
confirm_nothing_saved "$file"

run_with_secret "$good_token" token --server "http://127.0.0.1:$closed_port" --out-file "$file" --stdin
confirm_that 'nothing answers: exit 4, and so it says' "$([ "$code" -eq 4 ] && has_all "$out" "Could not check the token: nothing answers at 127.0.0.1:$closed_port" && echo "$yes" || echo "$no")" "exit $code: $out"
confirm_nothing_saved "$file"

# The answer names the rule itself, and the keyboard layout: the value is typed hidden, and in
# another layout its letters are not Latin, which nobody sees.
token_rule='It has a character no token has (a token has Latin letters, digits and . _ ~ + / - alone, and = at its end). Check the keyboard layout, and copy the token alone.'
clear_requests
run_with_secret 'has a space, and a quote"too' token --server "$hsm" --out-file "$file" --stdin
confirm_that 'not a token: exit 2, the rule is named, and nothing was sent' "$([ "$code" -eq 2 ] && has_all "$out" "$token_rule" && [ -z "$(requests)" ] && echo "$yes" || echo "$no")" "exit $code: $out; the requests are: $(requests)"
confirm_nothing_saved "$file"

clear_requests
run_with_secret "$token_in_russian" token --server "$hsm" --out-file "$file" --stdin
confirm_that 'typed with another keyboard layout: exit 2, the rule is named, and nothing was sent' "$([ "$code" -eq 2 ] && has_all "$out" "$token_rule" && [ -z "$(requests)" ] && echo "$yes" || echo "$no")" "exit $code: $out; the requests are: $(requests)"
confirm_nothing_saved "$file"

run_with_secret '' token --server "$hsm" --out-file "$file" --stdin
confirm_that 'nothing entered: exit 2' "$([ "$code" -eq 2 ] && has_all "$out" 'Nothing was entered.' && echo "$yes" || echo "$no")" "exit $code: $out"
confirm_nothing_saved "$file"

# A file that exists is somebody's: not replaced unasked, not even asked for.
printf 'the file of somebody else\n' > "$file"
clear_requests
run_with_secret "$good_token" token --server "$hsm" --out-file "$file" --stdin
confirm_that 'a file that exists: exit 5, before anything is asked or sent' "$([ "$code" -eq 5 ] && has_all "$out" "$file exists already" 'To replace it, add --force' && [ -z "$(requests)" ] && echo "$yes" || echo "$no")" "exit $code: $out; the requests are: $(requests)"
confirm_that 'the file is still the other one' "$([ "$(cat "$file")" = 'the file of somebody else' ] && echo "$yes" || echo "$no")" 'it is not'

run_with_secret "$good_token" token --server "$hsm" --out-file "$file" --stdin --force
confirm_that 'with --force the file is replaced: exit 0' "$([ "$code" -eq 0 ] && echo "$yes" || echo "$no")" "exit $code: $out"
confirm_saved_file "$file" "Authorization: Bearer $good_token"

# --- A file that appears while the token is typed ------------------------------------------------------------------

echo
echo 'A file that appears while the token is typed'

# The check before the value is typed finds nothing at the path. A second run, open at the same
# time, saves while this one waits for the person: the server of the test plays that run, and the
# file is there by the time the helper saves. What is there is somebody's, and stays.
run_with_secret "$appearing_token" token --server "$hsm" --out-file "$meanwhile_file" --stdin
confirm_that 'a file that appeared while the token was typed: exit 5, and it is not replaced' "$([ "$code" -eq 5 ] && has_all "$out" "$meanwhile_file exists already. To replace it, add --force." && [ "$(cat "$meanwhile_file" 2> /dev/null)" = 'the file of another run' ] && echo "$yes" || echo "$no")" "exit $code: $out; it is [$(cat "$meanwhile_file" 2> /dev/null)]"
confirm_that 'nothing is left next to it' "$([ "$(ls -A "$meanwhile_folder")" = 'hsm-auth.header' ] && echo "$yes" || echo "$no")" "there are: $(ls -A "$meanwhile_folder" | tr '\n' ' ')"

rm -f "$meanwhile_file"
run_with_secret "$appearing_token" token --server "$hsm" --out-file "$meanwhile_file" --stdin --force
confirm_that 'with --force the file that appeared is replaced: exit 0' "$([ "$code" -eq 0 ] && echo "$yes" || echo "$no")" "exit $code: $out"
confirm_saved_file "$meanwhile_file" "Authorization: Bearer $appearing_token"
rm -f "$meanwhile_file"

# A link to a folder stands at the path by then: the file is not moved into that folder. Without
# --force it is a file that is there; with it, a folder.
run_with_secret "$link_token" token --server "$hsm" --out-file "$meanwhile_file" --stdin
confirm_that 'a link to a folder that appeared, without --force: exit 5, and nothing entered the folder' "$([ "$code" -eq 5 ] && has_all "$out" "$meanwhile_file exists already" && lacks_all "$out" 'Saved' && [ -z "$(ls -A "$decoy")" ] && echo "$yes" || echo "$no")" "exit $code: $out; the folder holds: $(ls -A "$decoy" | tr '\n' ' ')"
rm -f "$meanwhile_file"
run_with_secret "$link_token" token --server "$hsm" --out-file "$meanwhile_file" --stdin --force
confirm_that 'a link to a folder that appeared, with --force: exit 5, a folder is not replaced, and nothing entered it' "$([ "$code" -eq 5 ] && has_all "$out" "$meanwhile_file is a folder." && [ -z "$(ls -A "$decoy")" ] && echo "$yes" || echo "$no")" "exit $code: $out; the folder holds: $(ls -A "$decoy" | tr '\n' ' ')"
rm -f "$meanwhile_file"

# Where no hard link can be made (a file system that keeps none), the file is saved by the move
# all the same. An ln that fails for sure stands in for such a file system.
mkdir -p "$root/no-ln"
printf '#!/usr/bin/env bash\nexit 1\n' > "$root/no-ln/ln"
chmod +x "$root/no-ln/ln"
PATH="$root/no-ln:$PATH" run_with_secret "$good_token" token --server "$hsm" --out-file "$meanwhile_file" --stdin
confirm_that 'where no hard link can be made: exit 0' "$([ "$code" -eq 0 ] && echo "$yes" || echo "$no")" "exit $code: $out"
confirm_saved_file "$meanwhile_file" "Authorization: Bearer $good_token"
rm -f "$meanwhile_file"

# The instant between the look and the move. A link to a folder that comes to stand at the path
# then is followed by the move and by the link alike (mv and ln take a file into a folder the
# path names): the helper sees it, takes what was taken in out again, and ends as the look would
# have ended the run. An ln and an mv of the test make the link first, then do what was asked.
mkdir -p "$root/in-the-instant"
printf '#!/usr/bin/env bash\n# A link to a folder comes to stand at the path in the instant since the look.\nfor last; do :; done\nif [ "${HSM_TEST_TAKE_IN:-}" = "$last" ]; then %s -s "$HSM_TEST_DECOY" "$last" || exit 1; fi\nexec %s "$@"\n' "$real_ln" "$real_ln" > "$root/in-the-instant/ln"
printf '#!/usr/bin/env bash\n# A link to a folder comes to stand at the path in the instant since the look.\nfor last; do :; done\nif [ "${HSM_TEST_TAKE_IN:-}" = "$last" ]; then %s -s "$HSM_TEST_DECOY" "$last" || exit 1; fi\nexec %s "$@"\n' "$real_ln" "$real_mv" > "$root/in-the-instant/mv"
chmod +x "$root/in-the-instant/ln" "$root/in-the-instant/mv"
for option in '' --force; do
  PATH="$root/in-the-instant:$PATH" HSM_TEST_TAKE_IN="$meanwhile_file" HSM_TEST_DECOY="$decoy" run_with_secret "$good_token" token --server "$hsm" --out-file "$meanwhile_file" --stdin $option
  said='exists already'
  [ -z "$option" ] || said='is a folder'
  confirm_that "a link to a folder that came in the instant since the look, ${option:-without --force}: exit 5, and nothing stays in the folder" "$([ "$code" -eq 5 ] && has_all "$out" "$meanwhile_file $said" && [ -L "$meanwhile_file" ] && [ -z "$(ls -A "$decoy")" ] && echo "$yes" || echo "$no")" "exit $code: $out; the folder holds: $(ls -A "$decoy" | tr '\n' ' ')"
  rm -f "$meanwhile_file"
done

# The same where no hard link can be made: the move that stands in for the link is looked after
# as well.
mkdir -p "$root/in-the-instant-without-ln"
cp "$root/no-ln/ln" "$root/in-the-instant-without-ln/ln"
cp "$root/in-the-instant/mv" "$root/in-the-instant-without-ln/mv"
PATH="$root/in-the-instant-without-ln:$PATH" HSM_TEST_TAKE_IN="$meanwhile_file" HSM_TEST_DECOY="$decoy" run_with_secret "$good_token" token --server "$hsm" --out-file "$meanwhile_file" --stdin
confirm_that 'a link to a folder that came in the instant since the look, where no hard link can be made: exit 5, and nothing stays in the folder' "$([ "$code" -eq 5 ] && has_all "$out" "$meanwhile_file exists already" && [ -L "$meanwhile_file" ] && [ -z "$(ls -A "$decoy")" ] && echo "$yes" || echo "$no")" "exit $code: $out; the folder holds: $(ls -A "$decoy" | tr '\n' ' ')"
rm -f "$meanwhile_file"

# A link of the way that is turned elsewhere while the value is typed, into a repository: the
# folder is looked at where it leads again before the save. The server of the test turns it.
mkdir -p "$root/outside" "$root/dotfiles/.git" "$root/dotfiles/notes"
rm -f "$root/switch"
ln -s "$root/outside" "$root/switch"
run_with_secret "$switching_token" token --server "$hsm" --out-file "$switch_file" --stdin
confirm_that 'a link of the way turned into a repository while the token was typed: exit 5, and nothing was saved' "$([ "$code" -eq 5 ] && has_all "$out" "$switch_file is inside a repository ($root_physical/dotfiles)" && lacks_all "$out" 'Saved' && [ -z "$(ls -A "$root/dotfiles/notes")" ] && echo "$yes" || echo "$no")" "exit $code: $out; the folder holds: $(ls -A "$root/dotfiles/notes" | tr '\n' ' ')"
rm -f "$root/switch"

# --- A bot token ------------------------------------------------------------------------------------------------

echo
echo 'A bot token'

clear_requests
run_with_secret "$bot_good" bot-token --out-file "$bot_file" --stdin
confirm_that 'a bot token Telegram knows: exit 0' "$([ "$code" -eq 0 ] && echo "$yes" || echo "$no")" "exit $code: $out $err"
confirm_that 'it names the bot getMe answered' "$(has_all "$out" 'the bot is @hsm_test_bot' "Saved $bot_file: bot @hsm_test_bot, token of 46 characters" && echo "$yes" || echo "$no")" "$out"
confirm_that 'one request reached Telegram, getMe of the token, with no header' "$([ "$(requests)" = "GET /bot$bot_good/getMe []" ] && echo "$yes" || echo "$no")" "the requests are: $(requests)"
confirm_saved_file "$bot_file" "{\"botName\":\"hsm_test_bot\",\"botToken\":\"$bot_good\"}"
confirm_that 'the prompt names the address of this machine, as not Telegram' "$(has_all "$out" "It is checked with getMe at $hsm, and not with Telegram, then saved to $bot_file" "Checking the token with getMe at $hsm ..." && echo "$yes" || echo "$no")" "$out"

run_with_secret "$bot_other" bot-token --out-file "$bot_file" --stdin --force
confirm_that 'a token Telegram does not know: exit 3, and the file is not replaced' "$([ "$code" -eq 3 ] && has_all "$out" 'Telegram did not accept the bot token (HTTP 401)' && echo "$yes" || echo "$no")" "exit $code: $out"
# The expected content is made before it is compared: escaped quotes inside a command substitution
# inside quotes are not read the same way by bash 3.2.
bot_file_content="{\"botName\":\"hsm_test_bot\",\"botToken\":\"$bot_good\"}"
bot_file_now="$(cat "$bot_file")"
confirm_that 'the file still holds the first token' "$([ "$bot_file_now" = "$bot_file_content" ] && echo "$yes" || echo "$no")" 'it is not'

# ok false is a refusal of the token with 401 and 404 alone. It comes with 429 and a 5xx as well:
# Telegram did not judge the token then, and to copy it again, as exit code 3 says, would be for
# nothing.
run_with_secret "$bot_no_verdict" bot-token --out-file "$bot_other_file" --stdin
confirm_that 'ok false on HTTP 200: exit 4, could not be checked, and with no advice to try again' "$([ "$code" -eq 4 ] && has_all "$out" 'Could not check the token: Telegram answered HTTP 200 without judging the token.' && lacks_all "$out" 'Try again' && echo "$yes" || echo "$no")" "exit $code: $out"
confirm_nothing_saved "$bot_other_file"

run_with_secret "$bot_busy" bot-token --out-file "$bot_other_file" --stdin
confirm_that 'ok false on HTTP 429: exit 4, could not be checked, and to try again' "$([ "$code" -eq 4 ] && has_all "$out" 'Could not check the token: Telegram answered HTTP 429 without judging the token. Try again in a minute.' && lacks_all "$out" 'did not accept' && echo "$yes" || echo "$no")" "exit $code: $out"
confirm_nothing_saved "$bot_other_file"

run_with_secret "$bot_down" bot-token --out-file "$bot_other_file" --stdin
confirm_that 'ok false on HTTP 503: exit 4, could not be checked, and to try again' "$([ "$code" -eq 4 ] && has_all "$out" 'Could not check the token: Telegram answered HTTP 503 without judging the token. Try again in a minute.' && echo "$yes" || echo "$no")" "exit $code: $out"
confirm_nothing_saved "$bot_other_file"

run_with_secret "$bot_gone" bot-token --out-file "$bot_other_file" --stdin
confirm_that 'ok false on HTTP 404: exit 3, for Telegram refused the token' "$([ "$code" -eq 3 ] && has_all "$out" 'Telegram did not accept the bot token (HTTP 404)' && echo "$yes" || echo "$no")" "exit $code: $out"
confirm_nothing_saved "$bot_other_file"

# The same for a bot token: the address is of this machine here, and the request goes there.
clear_requests
http_proxy="http://127.0.0.1:$closed_port" run_with_secret "$bot_busy" bot-token --out-file "$bot_other_file" --stdin
confirm_that 'a proxy in the environment, a bot token: the request reached this machine all the same' "$([ "$code" -eq 4 ] && [ "$(requests)" = "GET /bot$bot_busy/getMe []" ] && echo "$yes" || echo "$no")" "exit $code: $out; the requests are: $(requests)"

run_with_secret "$bot_no_name" bot-token --out-file "$bot_other_file" --stdin
confirm_that "no username in the answer: exit 4, could not be checked" "$([ "$code" -eq 4 ] && has_all "$out" "Telegram answered HTTP 200 without the bot's username" && echo "$yes" || echo "$no")" "exit $code: $out"

bot_token_rule='A bot token is two parts with a colon between, as @BotFather shows it: 123456789:AA... The first part is digits, the second Latin letters, digits, _ and -. Check the keyboard layout, and copy the token alone, without a space or a line break.'
clear_requests
run_with_secret '1234567890 has a space' bot-token --out-file "$bot_other_file" --stdin
confirm_that 'not a bot token: exit 2, the rule is named, and nothing was sent' "$([ "$code" -eq 2 ] && has_all "$out" "$bot_token_rule" && [ -z "$(requests)" ] && echo "$yes" || echo "$no")" "exit $code: $out; the requests are: $(requests)"
confirm_nothing_saved "$bot_other_file"

clear_requests
run_with_secret "$bot_in_russian" bot-token --out-file "$bot_other_file" --stdin
confirm_that 'a bot token typed with another keyboard layout: exit 2, the rule is named, and nothing was sent' "$([ "$code" -eq 2 ] && has_all "$out" "$bot_token_rule" && [ -z "$(requests)" ] && echo "$yes" || echo "$no")" "exit $code: $out; the requests are: $(requests)"
confirm_nothing_saved "$bot_other_file"

# With Telegram itself, the prompt says so and names no other address. Nothing is sent: the value
# is no token.
HSM_ASK_SECRET_TELEGRAM_API= run_with_secret '1234567890 has a space' bot-token --out-file "$bot_other_file" --stdin
confirm_that 'with Telegram itself the prompt says so, and names no other address' "$([ "$code" -eq 2 ] && has_all "$out" "It is checked with Telegram getMe, then saved to $bot_other_file" && lacks_all "$out" 'not with Telegram' 'getMe at' && [ -z "$(requests)" ] && echo "$yes" || echo "$no")" "exit $code: $out; the requests are: $(requests)"

# The certificate of Telegram is checked always: the option that skips the check is for the server
# of a self-signed HSM alone, and is refused before the token is read.
clear_requests
run_with_secret "$bot_good" bot-token --out-file "$bot_other_file" --stdin --skip-certificate-check
confirm_that '--skip-certificate-check for a bot token: exit 1, before the token is read or sent' "$([ "$code" -eq 1 ] && has_all "$out" 'Kind bot-token takes no --skip-certificate-check' && [ -z "$(requests)" ] && echo "$yes" || echo "$no")" "exit $code: $out; the requests are: $(requests)"
confirm_nothing_saved "$bot_other_file"

HSM_ASK_SECRET_TELEGRAM_API="http://127.0.0.1:$closed_port" run_with_secret "$bot_good" bot-token --out-file "$bot_other_file" --stdin
confirm_that 'Telegram not reached: exit 4, and where to set the bot instead' "$([ "$code" -eq 4 ] && has_all "$out" "Could not check the token: nothing answers at 127.0.0.1:$closed_port" 'set the bot in the web UI' && echo "$yes" || echo "$no")" "exit $code: $out"
confirm_nothing_saved "$bot_other_file"

# Where getMe is asked instead of Telegram is for the helper's own tests: an address of this
# machine alone. Anywhere else it is refused: the environment is the agent's to set, and a bot
# token is the person's to give to Telegram.
HSM_ASK_SECRET_TELEGRAM_API='https://attacker.example' run_with_secret "$bot_good" bot-token --out-file "$bot_other_file" --stdin
confirm_that 'HSM_ASK_SECRET_TELEGRAM_API with another machine: exit 1, and nothing was sent' "$([ "$code" -eq 1 ] && has_all "$out" 'HSM_ASK_SECRET_TELEGRAM_API must be an address of this machine' && [ -z "$(requests)" ] && echo "$yes" || echo "$no")" "exit $code: $out; the requests are: $(requests)"
confirm_nothing_saved "$bot_other_file"

# --- Where the file goes ----------------------------------------------------------------------------------------

echo
echo 'Where the file goes'

home_of_the_test="$root/home"
mkdir -p "$home_of_the_test"
default_file="$home_of_the_test/.hsm/hsm-auth.header"

HOME="$home_of_the_test" run_with_secret "$good_token" token --server "$hsm" --stdin
confirm_that 'without --out-file: ~/.hsm, made there and then' "$([ "$code" -eq 0 ] && has_all "$out" "Saved $default_file" && echo "$yes" || echo "$no")" "exit $code: $out"
confirm_saved_file "$default_file" "Authorization: Bearer $good_token"
confirm_that 'the folder .hsm is the user'"'"'s alone too (mode 700)' "$([ "$(mode_of "$home_of_the_test/.hsm")" = 700 ] && echo "$yes" || echo "$no")" "the mode is $(mode_of "$home_of_the_test/.hsm")"

HOME="$home_of_the_test" run_with_secret "$bot_good" bot-token --stdin
confirm_that 'a bot token goes to ~/.hsm/telegram-bot.json' "$([ "$code" -eq 0 ] && has_all "$out" "Saved $home_of_the_test/.hsm/telegram-bot.json" && echo "$yes" || echo "$no")" "exit $code: $out"

# A clone keeps a .git folder, a work tree and a submodule a .git file.
mkdir -p "$root/repo/.git" "$root/work tree"
printf 'gitdir: %s\n' "$root/repo/.git" > "$root/work tree/.git"
for repository in 'repo' 'work tree'; do
  inside="$root/$repository/deep/hsm-auth.header"
  run_without_input token --server "$hsm" --out-file "$inside" --dry-run
  confirm_that "a file in a $repository: exit 5, before anything is asked" "$([ "$code" -eq 5 ] && has_all "$out" "$inside is inside a repository ($root_physical/$repository)" && echo "$yes" || echo "$no")" "exit $code: $out"
  confirm_that "nothing was made under the $repository" "$([ -e "$root/$repository/deep" ] && echo "$no" || echo "$yes")" 'a folder was made'
done

# A path that ends in a slash names a folder: not a file to save to. (The move would take the
# file into it.)
run_without_input token --server "$hsm" --out-file "$root/with-slash/" --dry-run
confirm_that 'an --out-file that ends in a slash: exit 5, before anything is asked' "$([ "$code" -eq 5 ] && has_all "$out" "$root/with-slash/ names a folder, not a file" && echo "$yes" || echo "$no")" "exit $code: $out"
confirm_that 'nothing was made of it' "$([ -e "$root/with-slash" ] && echo "$no" || echo "$yes")" 'a folder was made'

# A link of the way takes the file into another folder, where a repository can be: a folder of
# dot files kept by stow, for one. The repository is looked for there, through more than one link,
# and where the folder is not there yet. A link out of a repository leads out of it.
mkdir -p "$root/dotfiles/.git" "$root/dotfiles/notes" "$root/outside"
ln -s "$root/dotfiles/notes" "$root/notes"
ln -s "$root/notes" "$root/again"
ln -s "$root/outside" "$root/repo/link"
for way in notes again; do
  for inside in "$root/$way/hsm-auth.header" "$root/$way/new/hsm-auth.header"; do
    run_without_input token --server "$hsm" --out-file "$inside" --dry-run
    confirm_that "a file in a folder the link $way leads to, in a repository: exit 5, before anything is asked" "$([ "$code" -eq 5 ] && has_all "$out" "$inside is inside a repository ($root_physical/dotfiles)" && echo "$yes" || echo "$no")" "exit $code: $out"
  done
done
confirm_that 'nothing was made under the link' "$([ -e "$root/notes/new" ] && echo "$no" || echo "$yes")" 'a folder was made'

# A link whose target is not there yet leads there all the same: the repository is looked for
# where the target is written, as an absolute way or as the way from the link's own folder.
ln -s "$root/dotfiles/not-there-yet" "$root/gone"
ln -s dotfiles/not-there-yet "$root/gone-relatively"
for way in gone gone-relatively; do
  inside="$root/$way/hsm-auth.header"
  run_without_input token --server "$hsm" --out-file "$inside" --dry-run
  confirm_that "a file where the link $way leads, its target not there yet, in a repository: exit 5" "$([ "$code" -eq 5 ] && has_all "$out" "$inside is inside a repository ($root_physical/dotfiles)" && echo "$yes" || echo "$no")" "exit $code: $out"
done

# A file where a folder is needed: it cannot be made one, and that is said before anything is
# asked.
printf 'x' > "$root/plain"
run_without_input token --server "$hsm" --out-file "$root/plain/hsm-auth.header" --dry-run
confirm_that 'a file where a folder is needed: exit 5, before anything is asked' "$([ "$code" -eq 5 ] && has_all "$out" 'cannot be reached' && echo "$yes" || echo "$no")" "exit $code: $out"

run_without_input token --server "$hsm" --out-file "$root/repo/link/hsm-auth.header" --dry-run
confirm_that 'a link out of a repository: exit 0, and the file would be where the link leads' "$([ "$code" -eq 0 ] && has_all "$out" "Save to:     $root/repo/link/hsm-auth.header" && echo "$yes" || echo "$no")" "exit $code: $out"

# A link that leads to itself leads nowhere: the run ends, and makes nothing.
mkdir -p "$root/cycle"
ln -s b "$root/cycle/a"
ln -s a "$root/cycle/b"
clear_requests
run_with_secret "$good_token" token --server "$hsm" --out-file "$root/cycle/a/hsm-auth.header" --stdin
confirm_that 'a link that leads to itself: exit 5, and nothing was asked or sent' "$([ "$code" -eq 5 ] && has_all "$out" 'more than 64 links' && [ -z "$(requests)" ] && echo "$yes" || echo "$no")" "exit $code: $out; the requests are: $(requests)"

cyrillic="$root/секреты с пробелом/токен.header"
run_with_secret "$good_token" token --server "$hsm" --out-file "$cyrillic" --stdin
confirm_that 'a path with spaces and letters outside ASCII: exit 0, and the path is read back as it is' "$([ "$code" -eq 0 ] && has_all "$out" "$cyrillic" && echo "$yes" || echo "$no")" "exit $code: $out"
confirm_saved_file "$cyrillic" "Authorization: Bearer $good_token"

# --- A dry run, and no terminal ----------------------------------------------------------------------------------

echo
echo 'A dry run, and no terminal'

dry_file="$root/dry/hsm-auth.header"
clear_requests
run_without_input token --server "$hsm" --out-file "$dry_file" --dry-run
confirm_that 'a dry run: exit 0, and says what it would do' "$([ "$code" -eq 0 ] && has_all "$out" 'Dry run: nothing is asked, sent or saved.' "Check with:  GET $hsm/api/v1/products" "Save to:     $dry_file" && echo "$yes" || echo "$no")" "exit $code: $out"
confirm_that 'nothing was asked, sent or saved' "$([ -z "$(requests)" ] && echo "$yes" || echo "$no")" "the requests are: $(requests)"
confirm_nothing_saved "$dry_file"
confirm_that 'a dry run says that nothing can be typed where there is no terminal, and the exit code' "$(has_all "$out" 'Typed into:  nowhere: there is no terminal' 'exit code 6' && echo "$yes" || echo "$no")" "$out"

run_without_input token --server "$hsm" --out-file "$dry_file" --dry-run --skip-certificate-check
confirm_that 'a dry run says that the certificate would not be checked' "$([ "$code" -eq 0 ] && has_all "$out" 'certificate of the server would not be checked' && echo "$yes" || echo "$no")" "exit $code: $out"

run_without_input token --server "$hsm" --out-file "$dry_file" --dry-run --stdin
confirm_that 'a dry run with --stdin says that the value would be read from standard input' "$([ "$code" -eq 0 ] && has_all "$out" 'Typed into:  standard input' && echo "$yes" || echo "$no")" "exit $code: $out"

run_without_input token --server "$hsm" --out-file "$file" --dry-run
confirm_that 'a dry run with a file that exists: exit 5' "$([ "$code" -eq 5 ] && has_all "$out" 'exists already' && echo "$yes" || echo "$no")" "exit $code: $out"

# No terminal to type into: the command for a terminal of the user's own, and nothing else. Its
# path has a space, a single quote and a $, quoted the way a shell reads them.
clear_requests
typed_file="$root/typed it's \$x/hsm-auth.header"
quote_open="'"
quote_inside="'\\''"
typed_quoted="$quote_open$root/typed it$quote_inside"'s $x/hsm-auth.header'"$quote_open"
run_without_input token --server "$hsm" --out-file "$typed_file"
confirm_that 'no terminal: exit 6, and the command for a terminal' "$([ "$code" -eq 6 ] && has_all "$out" 'no terminal here to type into' "bash '$helper' token --server '$hsm' --out-file $typed_quoted" && echo "$yes" || echo "$no")" "exit $code: $out"
confirm_that 'nothing was asked or sent' "$([ -z "$(requests)" ] && echo "$yes" || echo "$no")" "the requests are: $(requests)"
confirm_nothing_saved "$typed_file"
command="${out##*$'\n'    }"
again="$(eval "$command --dry-run" < /dev/null 2>&1)"
again_code=$?
confirm_that 'a shell runs the command as it is printed' "$([ "$again_code" -eq 0 ] && has_all "$again" 'Dry run: nothing is asked, sent or saved.' && echo "$yes" || echo "$no")" "exit $again_code: $again"

# An address with a slash at its end goes into the command as it was taken, as ask-secret.ps1
# names it.
run_without_input token --server "$hsm/" --out-file "$typed_file"
confirm_that 'no terminal, an address with a slash at its end: exit 6, and the command names the address as it was taken' "$([ "$code" -eq 6 ] && has_all "$out" "bash '$helper' token --server '$hsm' --out-file $typed_quoted" && echo "$yes" || echo "$no")" "exit $code: $out"

# A relative --out-file goes into the command as it was resolved, from the folder the helper ran
# in: the user runs the command from a folder of their own, and the agent waits for the file where
# it was resolved. A run that only prints the command makes nothing.
relative_folder="$root/relative"
mkdir -p "$relative_folder"
# As the helper names it: against the PWD of that folder. The shell writes a path its own way.
# Where TMPDIR ends in a slash (macOS), the name mktemp answers holds two in a row, and the PWD
# one: the expected file is taken from the folder, not spelled out from the name of the root.
relative_file="$(cd "$relative_folder" && pwd)/typed/hsm-auth.header"
test_folder="$PWD"
cd "$relative_folder"
run_without_input token --server "$hsm" --out-file typed/hsm-auth.header
cd "$test_folder"
confirm_that 'a relative --out-file, no terminal: exit 6, and the command names the file as it was resolved' "$([ "$code" -eq 6 ] && has_all "$out" "bash '$helper' token --server '$hsm' --out-file '$relative_file'" && echo "$yes" || echo "$no")" "exit $code: $out"
confirm_that 'nothing was made by the run that only prints the command' "$([ ! -e "$relative_folder/typed" ] && echo "$yes" || echo "$no")" 'a folder was made'
command="${out##*$'\n'    }"
cd "$root"
again="$(eval "$command --dry-run" < /dev/null 2>&1)"
again_code=$?
cd "$test_folder"
confirm_that 'a shell runs the command as it is printed, from another folder: the same file' "$([ "$again_code" -eq 0 ] && has_all "$again" "Save to:     $relative_file" && echo "$yes" || echo "$no")" "exit $again_code: $again"

run_without_input --help
confirm_that '--help: exit 0' "$([ "$code" -eq 0 ] && has_all "$out" 'Asks for a secret HSM needs' && echo "$yes" || echo "$no")" "exit $code: $out"

echo
if [ "$failures" -eq 0 ]; then
  echo "PASSED: $checks checks"
  exit 0
fi
echo "FAILED: $failures of $checks checks"
exit 1
