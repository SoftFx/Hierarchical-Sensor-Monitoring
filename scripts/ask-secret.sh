#!/usr/bin/env bash
# Asks for a secret HSM needs, checks it, and stores it where an agent can use it without seeing
# it (AGENT-SETUP.md, #2027): the twin of scripts/ask-secret.ps1 for macOS and Linux, with its
# kinds, files, messages and exit codes.
#
# An agent that sets up HSM must never see a secret: the person types it into this helper. It reads
# the value hidden, checks it before anything is saved, and writes it to a file only the user can
# read, outside any repository. It prints the kind, the length and the result of the check, never
# the value: the value is in no command line, no message, and no file but the one it is saved to.
#
#   ask-secret.sh token --server https://<HSM_DOMAIN>
#       An HSM personal token. Checked with GET <server>/api/v1/products, which answers 200 for a
#       token the server knows. Saved as one line, `Authorization: Bearer <token>`: the header
#       file of `curl -H @<file>`.
#   ask-secret.sh bot-token
#       A Telegram bot token. Checked with Telegram getMe, which answers the bot's username. Saved
#       as JSON, botName and botToken: the body of PATCH /api/v1/telegram-bot.
#
# Options:
#   --out-file <path>          Where to save. Default: the file of the kind under ~/.hsm, with
#                              access for the user alone.
#   --force                    Replace the file when it exists.
#   --skip-certificate-check   Kind token: do not check the certificate of the server, for a
#                              self-signed one. Whoever stands between this machine and the server
#                              can then read the token. Kind bot-token takes none: the certificate
#                              of Telegram is checked always.
#   --stdin                    Read the value from standard input instead of a terminal: for a
#                              password manager that pipes it, and for the helper's own tests.
#                              Nothing is echoed.
#   --dry-run                  Print what would be asked, checked and saved, where the value would
#                              be typed, and whether it can be saved. Nothing is asked, sent or
#                              saved.
#   --help                     This text.
#
# A file that is there is not replaced without --force, whatever came there while the value was
# typed, and a folder is not replaced at all. A path that ends in a slash names a folder, and is
# refused. The repository is looked for where the folder of the file really leads, through every
# link of its way: before anything is asked for, and again right before the file is saved.
#
# The value is typed into a terminal, hidden. The shell an agent runs commands in takes no typing:
# there the helper prints the command for the user to run in a terminal.
#
# The address Telegram is asked at instead of its own, HSM_ASK_SECRET_TELEGRAM_API, is for the
# helper's own tests: an address of this machine alone, which the prompt names.
#
# A request to an address of this machine goes there directly: a proxy of the environment would
# take the token off it over plain http, in clear. curl's own configuration file (.curlrc) is not
# read: nothing there makes the token travel where this text does not say.
#
# Exit codes: 0 saved; 1 wrong use; 2 nothing, or nothing that looks like the kind, was entered;
# 3 the server, or Telegram, rejected it; 4 it could not be checked; 5 it could not be saved;
# 6 there was no terminal to type into.
#
# Needs: bash 3.2, curl.

# Not traced: a trace prints every command with its values, the token included.
set +x
set +v
# No -e: a failure is answered with its own exit code, never with a command's.
set -uo pipefail
# Every folder and file made here is the user's alone from its first moment.
umask 077
# Bytes, not letters of a locale: what does not look like a token is not one.
export LC_ALL=C

readonly exit_usage=1 exit_not_a_token=2 exit_rejected=3 exit_not_checked=4 exit_not_saved=5 exit_no_terminal=6
readonly attempt_limit=3 timeout_seconds=30 value_limit=512
readonly telegram_api_default='https://api.telegram.org'

kind=''
server=''
out_file=''
force=0
skip_certificate_check=0
use_stdin=0
dry_run=0

usage() {
  # The comment at the top of this file, up to its first empty line.
  sed -n '2,/^$/p' "$0" | sed 's/^# \{0,1\}//'
}

fail() {
  # $1 = the exit code, the rest = what to say.
  local code="$1"
  shift
  printf '%s\n' "$@"
  exit "$code"
}

# Ctrl+C or a kill while the terminal shows nothing: the terminal gets its echo back, and no
# temporary file stays behind.
temporary_file=''
trap '[ -n "$temporary_file" ] && rm -f "$temporary_file"; [ -t 0 ] && stty echo 2>/dev/null; exit 130' INT TERM


while [ $# -gt 0 ]; do
  case "$1" in
    token|bot-token)
      [ -z "$kind" ] || fail $exit_usage "Two kinds were given: $kind and $1. One of them."
      kind="$1"
      ;;
    --server|--out-file)
      [ $# -ge 2 ] && [ -n "${2-}" ] || fail $exit_usage "$1 needs a value."
      if [ "$1" = --server ]; then server="$2"; else out_file="$2"; fi
      shift
      ;;
    --force) force=1 ;;
    --skip-certificate-check) skip_certificate_check=1 ;;
    --stdin) use_stdin=1 ;;
    --dry-run) dry_run=1 ;;
    -h|--help) usage; exit 0 ;;
    -*) fail $exit_usage "Unknown option $1. --help lists them." ;;
    *) fail $exit_usage "The kind is token or bot-token. --help says more." ;;
  esac
  shift
done

command -v curl > /dev/null 2>&1 || fail $exit_usage 'curl is needed, and was not found.'
case "$(uname -s)" in
  Linux*|Darwin*) ;;
  *) fail $exit_usage 'ask-secret.sh is for macOS and Linux. On Windows run ask-secret.ps1.' ;;
esac

[ -n "$kind" ] || fail $exit_usage 'Pass the kind, token or bot-token. --help says more.'
if [ "$kind" = token ]; then
  [ -n "$server" ] || fail $exit_usage 'Kind token needs --server, the address of the HSM server: https://<HSM_DOMAIN>.'
else
  [ -z "$server" ] || fail $exit_usage 'Kind bot-token takes no --server: the token is checked with Telegram.'
  # --insecure is not tied to one address: taken along from step 6 of AGENT-SETUP.md to the bot
  # token of step 10, it would hand the token to whoever stands between this machine and Telegram.
  [ "$skip_certificate_check" -eq 0 ] || fail $exit_usage 'Kind bot-token takes no --skip-certificate-check: the certificate of Telegram is checked always.'
fi

# Whether an authority ($1 = host[:port]) is this machine: localhost, 127.0.0.1 or ::1. A name
# is the same in any case, as the DNS and ask-secret.ps1 read it.
of_this_machine() {
  local name
  name="$(printf '%s' "$1" | tr 'A-Z' 'a-z')"
  case "$name" in
    localhost|localhost:*|127.0.0.1|127.0.0.1:*|'[::1]'|'[::1]':*) return 0 ;;
    *) return 1 ;;
  esac
}

# An absolute http or https address without user information, query or fragment, cut after its
# path: scheme://host[:port][/path]. Plain http is taken from this machine alone: to any other
# address the token would travel in clear. Sets address_root (the address) and authority (its
# host[:port]), or answers the usage error. $1 = the address, $2 = how the option is called.
address_root() {
  local scheme rest path
  case "$1" in
    https://*) scheme=https ;;
    http://*) scheme=http ;;
    *) fail $exit_usage "$2 must be an address like https://<HSM_DOMAIN>, without a password or a query." ;;
  esac
  # The address is not repeated in what follows: what was given there is not ours to print.
  case "$1" in *[[:space:]]*|*'@'*|*'?'*|*'#'*)
    fail $exit_usage "$2 must be an address like https://<HSM_DOMAIN>, without a password or a query." ;;
  esac
  # Nothing in it that a shell would read: the address is in the command printed for a terminal.
  # (A case pattern, not a parameter expansion: in the latter a / ends the pattern, brackets or not.)
  case "$1" in *[!]A-Za-z0-9._~:/[-]*)
    fail $exit_usage "$2 must be an address like https://<HSM_DOMAIN>, of letters, digits and -._~:/[] alone." ;;
  esac
  rest="${1#*://}"
  authority="${rest%%/*}"
  path="${rest#"$authority"}"
  [ -n "$path" ] || path='/'
  [ -n "$authority" ] || fail $exit_usage "$2 must be an address like https://<HSM_DOMAIN>, without a password or a query."
  if [ "$scheme" = http ] && ! of_this_machine "$authority"; then
    fail $exit_usage "$2 must be https://. Plain http:// is taken from localhost, 127.0.0.1 and ::1 alone."
  fi
  address_root="${scheme}://${authority}${path%/}"
}

if [ "$kind" = token ]; then
  address_root "$server" --server
  server_root="$address_root"
  server_authority="$authority"
fi
telegram_root="$telegram_api_default"
telegram_authority="${telegram_api_default#*://}"
telegram_of_this_machine=0
if [ -n "${HSM_ASK_SECRET_TELEGRAM_API-}" ]; then
  # Where getMe is asked instead of Telegram: for the helper's own tests, an address of this
  # machine alone. The environment is the agent's to set, and the bot token is the person's to
  # give to Telegram: anywhere else it is refused, and of this machine the prompt says so.
  address_root "$HSM_ASK_SECRET_TELEGRAM_API" HSM_ASK_SECRET_TELEGRAM_API
  of_this_machine "$authority" || fail $exit_usage 'HSM_ASK_SECRET_TELEGRAM_API must be an address of this machine (localhost, 127.0.0.1 or ::1): the bot token is checked with Telegram.'
  telegram_root="$address_root"
  telegram_authority="$authority"
  telegram_of_this_machine=1
fi

kind_name='personal token'
default_file='hsm-auth.header'
if [ "$kind" = bot-token ]; then
  kind_name='bot token'
  default_file='telegram-bot.json'
fi

if [ -n "$out_file" ]; then
  case "$out_file" in
    /*) target="$out_file" ;;
    *) target="$PWD/$out_file" ;;
  esac
else
  [ -n "${HOME-}" ] || fail $exit_not_saved 'HOME is not set: pass --out-file.'
  target="$HOME/.hsm/$default_file"
fi
# A path that ends in a slash names a folder, and the move would take the file into it.
case "$target" in
  */) fail $exit_not_saved "$target names a folder, not a file: --out-file takes the path of a file, without a slash at the end." ;;
esac
target_folder="${target%/*}"

# The root of the repository the folder lies in, or nothing. A work tree and a submodule keep a
# .git file, a clone a .git folder. The folder need not exist.
find_repository() {
  local folder="$1" parent name
  while :; do
    for name in .git .hg .svn; do
      if [ -e "$folder/$name" ] || [ -L "$folder/$name" ]; then
        printf '%s\n' "$folder"
        return 0
      fi
    done
    parent="${folder%/*}"
    [ -n "$parent" ] || parent='/'
    [ "$parent" != "$folder" ] || return 0
    folder="$parent"
  done
}

# The folder as the file system knows it: every link of its way followed (pwd -P), as the file is
# saved through them. A link can take the file into another folder, where a repository can be (a
# folder of dot files kept by stow, for one), and a link whose target is not there yet leads there
# all the same: it is followed as it is written (readlink). The folder need not be there: what is
# not there yet can be no link, and is appended as it is written. Nothing when the way cannot be
# followed: something that is no folder is in it, or more than 64 links are. A subshell: the
# folder this runs in is not changed.
physical_folder() (
  folder="$1"
  rest=''
  followed=0
  # A file in the root (/x) has the empty string for its folder.
  [ -n "$folder" ] || folder='/'
  while ! now="$(cd -P "$folder" 2> /dev/null && pwd -P)"; do
    # Up to the nearest folder of the way that is there, keeping what is not.
    while ! now="$(cd -P "$folder" 2> /dev/null && pwd -P)"; do
      [ "$folder" != / ] || exit 1
      rest="/${folder##*/}$rest"
      parent="${folder%/*}"
      [ -n "$parent" ] && [ "$parent" != "$folder" ] || parent='/'
      folder="$parent"
    done
    first="${rest#/}"
    first="${first%%/*}"
    way="$now/$first"
    if [ -L "$way" ]; then
      # A link the file system could not follow: its target is not there, or it leads to itself.
      followed=$((followed + 1))
      [ "$followed" -le 64 ] || exit 1
      link="$(readlink "$way")" || exit 1
      case "$link" in /*) ;; *) link="$now/$link" ;; esac
      folder="$link${rest#"/$first"}"
      rest=''
    elif [ -e "$way" ]; then
      # Something that is no folder is in the way, and cannot be made one.
      exit 1
    else
      break
    fi
  done
  [ -z "$rest" ] || now="${now%/}"
  printf '%s%s\n' "$now" "$rest"
)

# Why the file that is at the path ($1) stops the run, or nothing: without --force any file, a
# link to a folder included; with it a folder alone, a link to one included.
file_there_problem() {
  if [ -e "$1" ] || [ -L "$1" ]; then
    [ "$force" -eq 1 ] || { echo "$1 exists already. To replace it, add --force."; return 0; }
    [ ! -d "$1" ] || { echo "$1 is a folder."; return 0; }
  fi
  return 1
}

# What is said when the folder of the file cannot be gone into.
unreachable_message() {
  echo "$target cannot be saved: the folder $target_folder cannot be reached (something that is no folder is in its way, or it leads through more than 64 links)."
}

# What is to say when the folder of the file cannot be gone into, or lies in a repository, or
# nothing. Looked at before anything is asked for, and again right before the file is saved: a
# link of the way can have been turned elsewhere while the value was typed.
repository_problem() {
  local physical repository
  physical="$(physical_folder "$target_folder")" || { unreachable_message; return 0; }
  repository="$(find_repository "$physical")"
  [ -z "$repository" ] || echo "$target is inside a repository ($repository), where a file can be committed. Pass --out-file with a path outside it."
  return 0
}

# Whether the file can be saved is known before anything is asked for: nobody types a token that
# cannot be kept. The folder is looked at where it really leads.
problem="$(repository_problem)"
[ -z "$problem" ] || fail $exit_not_saved "$problem"
problem="$(file_there_problem "$target")"
[ -z "$problem" ] || fail $exit_not_saved "$problem"

access_note='access: your user only'

if [ "$dry_run" -eq 1 ]; then
  echo 'Dry run: nothing is asked, sent or saved.'
  printf 'Kind:        %s\n' "$kind_name"
  if [ "$kind" = token ]; then
    printf 'Check with:  GET %s, the token in the Authorization header\n' "$server_root/api/v1/products"
  else
    printf 'Check with:  GET %s/bot<token>/getMe\n' "$telegram_root"
  fi
  folder_note=''
  [ -e "$target_folder" ] || folder_note=' (its folder would be made)'
  printf 'Save to:     %s, %s%s\n' "$target" "$access_note" "$folder_note"
  if [ "$use_stdin" -eq 1 ] && [ ! -t 0 ]; then
    typed_into='standard input'
  elif [ "$use_stdin" -eq 1 ] || [ -t 0 ]; then
    typed_into='the terminal this runs in'
  else
    typed_into='nowhere: there is no terminal, and no window is opened. The command for a terminal is printed (exit code 6)'
  fi
  printf 'Typed into:  %s\n' "$typed_into"
  [ "$skip_certificate_check" -eq 0 ] || echo 'The certificate of the server would not be checked.'
  exit 0
fi

# A word for a shell the helper does not know: in single quotes, where nothing is read. A single
# quote inside is written outside them, as '\''. The word is cut at every single quote and put
# together again: bash 3.2 reads the backslashes of a replacement its own way.
shell_quote() {
  local rest head result single outside
  single="'"
  outside="'\\''"
  rest="$1"
  result="$single"
  while :; do
    case "$rest" in
      *"$single"*)
        head="${rest%%"$single"*}"
        rest="${rest#*"$single"}"
        result="$result$head$outside" ;;
      *) break ;;
    esac
  done
  printf '%s' "$result$rest$single"
}

if [ "$use_stdin" -eq 0 ] && [ ! -t 0 ]; then
  # No terminal to type into: the value is typed somewhere else.
  own_path="$0"
  case "$own_path" in /*) ;; *) own_path="$PWD/$own_path" ;; esac
  own_command="bash $(shell_quote "$own_path") $kind"
  # The address as it was taken too, as ask-secret.ps1 names it: one command for one address,
  # whatever slash ended the one that was given.
  [ -z "$server" ] || own_command="$own_command --server $(shell_quote "$server_root")"
  # The file as it was resolved here, not as it was given: the command is run from a folder of the
  # user's own, and the agent waits for the file where this run resolved it.
  [ -z "$out_file" ] || own_command="$own_command --out-file $(shell_quote "$target")"
  [ "$force" -eq 0 ] || own_command="$own_command --force"
  [ "$skip_certificate_check" -eq 0 ] || own_command="$own_command --skip-certificate-check"
  echo 'There is no terminal here to type into, and no window was opened.'
  echo 'To type the token, run this in a terminal:'
  echo "    $own_command"
  exit $exit_no_terminal
fi

# After the way out without a terminal: a run that only prints the command makes nothing.
[ -d "$target_folder" ] || mkdir -p "$target_folder" || fail $exit_not_saved "The folder $target_folder cannot be made."

echo
if [ "$kind" = token ]; then
  echo 'HSM personal token'
  echo 'Where to get it: the HSM web UI, the menu under your user name, Personal tokens. The token is shown once.'
  echo 'Paste the token and press Enter. Nothing is shown while you paste.'
  echo "It is checked with GET $server_root/api/v1/products, then saved to $target, $access_note."
else
  echo 'Telegram bot token'
  echo 'Where to get it: in Telegram, the chat with @BotFather: /mybots, the bot, API Token (/newbot makes a bot).'
  echo 'Paste the token and press Enter. Nothing is shown while you paste.'
  if [ "$telegram_of_this_machine" -eq 1 ]; then
    echo "It is checked with getMe at $telegram_root, and not with Telegram, then saved to $target, $access_note."
  else
    echo "It is checked with Telegram getMe, then saved to $target, $access_note."
  fi
fi

# The value, hidden: nothing of what is typed or pasted is shown. Sets value.
read_value() {
  value=''
  if [ "$use_stdin" -eq 1 ] && [ ! -t 0 ]; then
    printf 'Token: '
    IFS= read -r value || :
    return 0
  fi
  IFS= read -r -s -p 'Token: ' value || :
  echo
}

# Why the value cannot be a token of the kind, or nothing. The value is never in the answer.
# Of another shape, the person is told the rule itself, and the keyboard layout to check: the
# value is typed hidden, and with another layout its letters are not Latin, which nobody sees.
shape_problem() {
  [ -n "$value" ] || { echo 'Nothing was entered.'; return 0; }
  if [ "${#value}" -gt "$value_limit" ]; then
    echo "It has ${#value} characters, more than any token. Copy the token alone."
    return 0
  fi
  if [ "$kind" = bot-token ]; then
    [[ "$value" =~ ^[0-9]+:[A-Za-z0-9_-]+$ ]] && return 0
    echo 'A bot token is two parts with a colon between, as @BotFather shows it: 123456789:AA... The first part is digits, the second Latin letters, digits, _ and -. Check the keyboard layout, and copy the token alone, without a space or a line break.'
    return 0
  fi
  [[ "$value" =~ ^[A-Za-z0-9._~+/-]+=*$ ]] && return 0
  echo 'It has a character no token has (a token has Latin letters, digits and . _ ~ + / - alone, and = at its end). Check the keyboard layout, and copy the token alone.'
}

# $1 = an address. Sets the option that makes a request to an address of this machine go there
# directly: direct_option (--noproxy) and direct_value, or nothing. A proxy of the environment
# would take the token off this machine, over plain http in clear. In two words: curl answers
# "is unknown" to --noproxy=<list> (curl 7.88 and 8.14 were asked).
set_direct_option() {
  direct_option=''
  direct_value=''
  local authority="${1#*://}"
  authority="${authority%%/*}"
  if of_this_machine "$authority"; then
    direct_option=--noproxy
    direct_value='*'
  fi
}

# One GET. What is secret is in curl's configuration, read here from its standard input: in no
# command line, where `ps` would show it, and in no file. $@ = the address and curl's options; the
# configuration comes on the standard input, from a process substitution. Sets status (000 when
# the road itself failed), body and curl_code. The function is never called in a pipeline, where
# it would run in a subshell and lose what it sets.
curl_get() {
  local answer
  if [ "$skip_certificate_check" -eq 1 ]; then
    set -- --insecure "$@"
  fi
  # -q, as the first argument alone it counts: curl's own configuration file is not read, whatever
  # is in it.
  curl_code=0
  answer="$(curl -q -s --max-time "$timeout_seconds" --config - -w '
%{http_code}' ${direct_option:+"$direct_option" "$direct_value"} "$@")" || curl_code=$?
  status="${answer##*$'\n'}"
  body="${answer%$'\n'*}"
}

# What went wrong on the road, in a word: curl's own text is not shown, it can carry the address.
road_kind() {
  case "$1" in
    5|6) echo resolve ;;
    7|52|55|56) echo connect ;;
    28) echo timeout ;;
    35) echo closed ;;
    51|53|54|58|59|60|64|66|77|80|82|83|90|91) echo certificate ;;
    *) echo "curl exit $1" ;;
  esac
}

# $1 = the road's kind, $2 = who did not answer, $3 = the option that skips the certificate check,
# for a server whose certificate the user may decide to take. Nothing for Telegram: its
# certificate is checked always, and a bot token takes no such option.
road_problem() {
  local advice=''
  [ -z "${3-}" ] || advice=" (with a self-signed one, add $3)"
  case "$1" in
    certificate) echo "the certificate of $2 is not trusted$advice" ;;
    closed) echo "the connection to $2 was closed while it was made. Most often the certificate of $2 is not trusted$advice; a server that closes the connection does the same" ;;
    resolve) echo "the name $2 cannot be resolved. Check the address" ;;
    connect) echo "nothing answers at $2. Check the address and the network" ;;
    timeout) echo "$2 did not answer within $timeout_seconds seconds" ;;
    *) echo "the request failed ($1)" ;;
  esac
}

# The check of AGENT-SETUP.md, step 6: GET /api/v1/products answers 200 for a token the server
# knows. Sets problem and code when the token is not accepted.
check_personal_token() {
  local skip_option
  skip_option=--skip-certificate-check
  echo "Checking the token with GET $server_root/api/v1/products ..."
  set_direct_option "$server_root"
  curl_get -o /dev/null "$server_root/api/v1/products" < <(printf 'header = "Authorization: Bearer %s"\n' "$value")
  problem=''
  code=$exit_not_checked
  if [ "$curl_code" -ne 0 ]; then
    problem="Could not check the token: $(road_problem "$(road_kind "$curl_code")" "$server_authority" "$skip_option")."
    return 0
  fi
  case "$status" in
    200)
      echo '  accepted (HTTP 200).'
      return 0
      ;;
    401)
      code=$exit_rejected
      problem='The server did not accept the token (HTTP 401): it is no token of this server, or it was revoked.'
      ;;
    403)
      code=$exit_rejected
      problem='The server knows the token but lets it not use the management API (HTTP 403).'
      ;;
    3[0-9][0-9])
      problem="Could not check the token: $server_authority sends elsewhere (HTTP $status), and the token is not sent after a redirect. Give the address it points to."
      ;;
    404)
      problem="Could not check the token: there is no $server_root/api/v1/products (HTTP 404). Is that the address of the HSM server?"
      ;;
    *)
      problem="Could not check the token: the server answered HTTP $status."
      ;;
  esac
}

# Telegram getMe answers the username of the bot: the botName of the file, and the proof that the
# token is the bot's. Sets username; sets problem and code when the token is not accepted.
check_bot_token() {
  local ok
  if [ "$telegram_of_this_machine" -eq 1 ]; then
    echo "Checking the token with getMe at $telegram_root ..."
  else
    echo 'Checking the token with Telegram getMe ...'
  fi
  set_direct_option "$telegram_root"
  curl_get < <(printf 'url = "%s/bot%s/getMe"\n' "$telegram_root" "$value")
  problem=''
  code=$exit_not_checked
  if [ "$curl_code" -ne 0 ]; then
    # The option that skips the certificate check is not named here: a bot token takes none.
    problem="Could not check the token: $(road_problem "$(road_kind "$curl_code")" "$telegram_authority" ''). Where Telegram cannot be reached, set the bot in the web UI (Configuration -> Settings, tab Telegram)."
    return 0
  fi
  ok="$(printf '%s' "$body" | sed -nE 's/.*"ok"[[:space:]]*:[[:space:]]*(true|false).*/\1/p' | tail -n 1)"
  username="$(printf '%s' "$body" | sed -nE 's/.*"username"[[:space:]]*:[[:space:]]*"([A-Za-z0-9_]*)".*/\1/p' | tail -n 1)"
  if [ "$ok" = true ] && [[ "$username" =~ ^[A-Za-z0-9_]{5,32}$ ]]; then
    echo "  accepted: the bot is @$username."
    return 0
  fi
  if [ "$ok" = false ]; then
    # A refusal of the token comes with 401 (no token of a bot, or revoked) and 404 alone. ok false
    # comes with 429 and a 5xx as well: Telegram did not judge the token then, and a person sent
    # to copy it again is sent for nothing.
    case "$status" in
      401|404)
        code=$exit_rejected
        problem="Telegram did not accept the bot token (HTTP $status): it is no token of a bot, or it was revoked."
        ;;
      # Telegram asks to wait, or is out of reach for the moment: the same ask again later.
      429|5[0-9][0-9])
        problem="Could not check the token: Telegram answered HTTP $status without judging the token. Try again in a minute."
        ;;
      *)
        problem="Could not check the token: Telegram answered HTTP $status without judging the token."
        ;;
    esac
    return 0
  fi
  problem="Could not check the token: Telegram answered HTTP $status without the bot's username."
}

# A folder, or a link to one, that came to stand at the path in the instant since the look took
# the file in, as a move or a link takes a file into any folder it names: what was taken in is
# taken out again, and the run ends as the look would have ended it. (The file made for the save
# and its name inside the folder are $temporary_file and $taken_in.)
take_out_again() {
  if [ "$taken_in" -ef "$temporary_file" ]; then
    rm -f "$taken_in" || fail $exit_not_saved "$target cannot be saved: the file was taken into $taken_in. Remove it by hand."
  fi
  rm -f "$temporary_file"
  problem="$(file_there_problem "$target")"
  [ -n "$problem" ] || problem="$target cannot be saved: a folder came to stand at the path, and took the file in."
  fail $exit_not_saved "$problem"
}

# The file takes its content in a new file of its folder, the user's alone from its first byte,
# and takes its place at the end: a link of the same name is replaced, never written through.
# The access is read off the new file before that, for it is the same file after it: what is
# there is not replaced by a file that cannot be kept the user's alone. What is at the path is
# looked at again right before: the look before the value was typed is minutes ago, and a second
# run, open at the same time, may have saved first. The folder is looked at where it leads again
# as well: a link of its way can have been turned elsewhere. $1 = the content, without the line
# feed at its end.
save_file() {
  local mode problem taken_in moved
  problem="$(repository_problem)"
  if [ -n "$problem" ]; then
    fail $exit_not_saved "$problem"
  fi
  temporary_file="$(mktemp "$target_folder/.ask-secret.XXXXXX")" || fail $exit_not_saved "$target cannot be saved: no file could be made next to it."
  chmod 600 "$temporary_file" 2> /dev/null || { rm -f "$temporary_file"; fail $exit_not_saved "$target cannot be saved: its access could not be made the user's alone."; }
  printf '%s\n' "$1" > "$temporary_file" || { rm -f "$temporary_file"; fail $exit_not_saved "$target cannot be saved: $temporary_file could not be written."; }
  # A file system that keeps no access rights answers the chmod, and keeps another mode.
  mode="$(stat -c '%a' "$temporary_file" 2> /dev/null || stat -f '%Lp' "$temporary_file" 2> /dev/null)"
  if [ "$mode" != 600 ]; then
    rm -f "$temporary_file"
    fail $exit_not_saved "$target cannot be saved: its access is not the user's alone (mode $mode). Choose a folder of a file system that keeps access rights."
  fi
  problem="$(file_there_problem "$target")"
  if [ -n "$problem" ]; then
    rm -f "$temporary_file"
    fail $exit_not_saved "$problem"
  fi
  taken_in="$target/${temporary_file##*/}"
  moved=0
  if [ "$force" -eq 1 ]; then
    mv -f "$temporary_file" "$target" || { rm -f "$temporary_file"; fail $exit_not_saved "$target cannot be saved: it could not be moved into place."; }
    moved=1
  elif ln "$temporary_file" "$target" 2> /dev/null; then
    # Without --force nothing that is there is replaced: link makes the name in one step, or
    # answers that it is taken, whatever came there since the look above. A folder, or a link to
    # one, that came to stand at the path in that instant takes the link in: what was taken in
    # is taken out again. Else the file has its name, and the one made for the save goes.
    if [ "$target" -ef "$temporary_file" ]; then
      rm -f "$temporary_file" || echo "A second name of the file is left next to it, and could not be removed: $temporary_file. Remove it by hand."
    else
      take_out_again
    fi
  else
    problem="$(file_there_problem "$target")"
    if [ -n "$problem" ]; then
      rm -f "$temporary_file"
      fail $exit_not_saved "$problem"
    fi
    # No link was made, and nothing is at the path: so it is where the file system keeps no hard
    # links. The move takes the file to its place there, whatever made the link fail.
    mv -f "$temporary_file" "$target" || { rm -f "$temporary_file"; fail $exit_not_saved "$target cannot be saved: it could not be moved into place."; }
    moved=1
  fi
  # A folder, or a link to one, that came to stand at the path in the instant since the look takes
  # a move in, as it takes any move: what was taken in comes out again, and the run ends as the
  # look would have ended it.
  if [ "$moved" -eq 1 ] && [ -d "$target" ]; then
    mv -f "$taken_in" "$temporary_file" || fail $exit_not_saved "$target cannot be saved: the file was taken into $taken_in. Remove it by hand."
    take_out_again
  fi
  temporary_file=''
}


value=''
username=''
attempts=0
piped=0
if [ "$use_stdin" -eq 1 ] && [ ! -t 0 ]; then
  piped=1
fi
while :; do
  read_value
  problem=''
  code=$exit_not_a_token
  # Spaces around the token, as a paste brings them, are cut away.
  value="${value#"${value%%[![:space:]]*}"}"
  value="${value%"${value##*[![:space:]]}"}"
  nothing=0
  [ -n "$value" ] || nothing=1
  problem="$(shape_problem)"
  if [ -z "$problem" ]; then
    if [ "$kind" = token ]; then
      check_personal_token
    else
      check_bot_token
    fi
  fi
  [ -n "$problem" ] || break
  value=''
  attempts=$((attempts + 1))
  if [ "$attempts" -ge "$attempt_limit" ] || [ "$piped" -eq 1 ] || [ "$nothing" -eq 1 ]; then
    fail "$code" "$problem"
  fi
  echo "$problem"
  echo 'Paste it again, or press Enter to stop.'
done

if [ "$kind" = token ]; then
  content="Authorization: Bearer $value"
  what="personal token, ${#value} characters"
else
  content="{\"botName\":\"$username\",\"botToken\":\"$value\"}"
  what="bot @$username, token of ${#value} characters"
fi
value=''
save_file "$content"
content=''

echo "Saved $target: $what, $access_note."
