"""Q6: generate a host config directory with N log sources carrying the rules (half NLog+FIX, half
JSON), the base file, the guard and the store sink; optionally a tests file (vector test) with two
sample-line tests per source, and optionally one test that must fail.

Usage: python gen_q6.py <out dir> <sources> [--tests] [--failing-test]
"""
import os
import sys

out, n = sys.argv[1], int(sys.argv[2])
with_tests = "--tests" in sys.argv
failing = "--failing-test" in sys.argv
os.makedirs(out, exist_ok=True)
for f in os.listdir(out):
    os.remove(os.path.join(out, f))

W = "/work/vector"
open(f"{out}/00-global.yaml", "w").write(open(f"{W}/base/00-global.yaml").read())
open(f"{out}/80-guard.yaml", "w").write(open(f"{W}/guard/80-guard.yaml").read())
sink = open(f"{W}/sinks/90-sink-store.yaml").read().replace('inputs: ["out_*"]', "inputs: [out_guard]")
open(f"{out}/90-sink-store.yaml", "w").write(sink)
fix = open(f"{W}/load/rules/20-src-fix.yaml").read()
js = open(f"{W}/load/rules/21-src-json.yaml").read()

tests = ["tests:"]
for i in range(n):
    kind = "fix" if i % 2 == 0 else "json"
    sid = f"{kind}{i:02d}"
    text = (fix if kind == "fix" else js)
    text = text.replace(f"src_{kind}", f"src_{sid}").replace(f"out_{kind}", f"rules_{sid}")
    text = text.replace(f"/var/log/app/load/{kind}/*.log", f"/var/log/app/app{i:02d}/{kind}/*.log")
    text = text.replace('.application = "load"', f'.application = "app{i:02d}"')
    open(f"{out}/{10 + i:02d}-src-{sid}.yaml", "w").write(text)
    if kind == "fix":
        tests += [
            f"  - name: {sid} masks FIX credentials and splits the layout",
            "    inputs:",
            f"      - insert_at: rules_{sid}",
            "        type: log",
            "        log_fields:",
            "          message: '2026-12-05 10:00:00.1234|7|INFO|Gw.Session|OUT 8=FIX.4.4|35=A|553=user1|554=s3cret|925=n3w|1=ACC9|58=hello|10=001|'",
            "    outputs:",
            f"      - extract_from: rules_{sid}",
            "        conditions:",
            "          - type: vrl",
            "            source: |",
            '              assert_eq!(.level, "INFO")',
            '              assert_eq!(.logger, "Gw.Session")',
            '              assert!(!contains(string!(.message), "s3cret"))',
            '              assert!(contains(string!(.message), "|554=***|925=***|1=***|"))',
            f"  - name: {sid} keeps a line that is not in the layout",
            "    inputs:",
            f"      - insert_at: rules_{sid}",
            "        type: log",
            "        log_fields:",
            "          message: 'free text 554=abc'",
            "    outputs:",
            f"      - extract_from: rules_{sid}",
            "        conditions:",
            "          - type: vrl",
            "            source: |",
            '              assert!(!exists(.level))',
            '              assert_eq!(.message, "free text 554=abc")',
        ]
    else:
        tests += [
            f"  - name: {sid} masks JSON credential keys and parses",
            "    inputs:",
            f"      - insert_at: rules_{sid}",
            "        type: log",
            "        log_fields:",
            '          message: \'{"ts":"2026-12-05T10:00:00.123Z","msg":"hi","request":{"apiKey":"k1","Password":"p1"},"token":"t1"}\'',
            "    outputs:",
            f"      - extract_from: rules_{sid}",
            "        conditions:",
            "          - type: vrl",
            "            source: |",
            '              assert_eq!(.message, "hi")',
            '              assert_eq!(.request.apiKey, "***")',
            '              assert_eq!(.request.Password, "***")',
            '              assert_eq!(.token, "***")',
            f"  - name: {sid} keeps a line that is not JSON",
            "    inputs:",
            f"      - insert_at: rules_{sid}",
            "        type: log",
            "        log_fields:",
            "          message: 'not json token=abc'",
            "    outputs:",
            f"      - extract_from: rules_{sid}",
            "        conditions:",
            "          - type: vrl",
            "            source: |",
            '              assert_eq!(.message, "not json token=abc")',
        ]
if failing:
    tests += [
        "  - name: a rule that leaks (expected to fail)",
        "    inputs:",
        "      - insert_at: rules_fix00",
        "        type: log",
        "        log_fields:",
        "          message: '2026-12-05 10:00:00.1234|7|INFO|Gw|OUT 8=FIX.4.4|96=rawpass|10=001|'",
        "    outputs:",
        "      - extract_from: rules_fix00",
        "        conditions:",
        "          - type: vrl",
        "            source: |",
        '              assert!(!contains(string!(.message), "rawpass"), message: "tag 96 is not masked")',
    ]
if with_tests:
    open(f"{out}/95-tests.yaml", "w").write("\n".join(tests) + "\n")
print(f"{out}: {len(os.listdir(out))} files, {sum(os.path.getsize(os.path.join(out, f)) for f in os.listdir(out))} bytes")
