/*
 * hsm_agent_logs.h - product logs on Windows (#2040, part W2): the C ABI of the static library
 * hsm_agent_logs_ffi.lib (src/probe-linux/hsm-agent-logs-ffi), which the HSM agent links.
 *
 * The agent's worker thread opens one handle and calls hsm_logs_pass after it wrote the host
 * configuration it fetched into its handover file, and every 30 s besides; hsm_logs_readings turns
 * the status a pass returned into the values of the product logs sensors (the table is the golden
 * tests/contracts/product-logs/sensors.json). A handle is used from one thread at a time.
 *
 * Re-entry and overlap: hsm_logs_pass calls the hsm_logs_host_t callbacks. A callback may call
 * hsm_logs_readings, hsm_logs_sensor_table and hsm_logs_free. A call of hsm_logs_pass on a handle
 * that is in a pass (from a callback, or from another thread) returns NULL with an error and does
 * nothing. hsm_logs_close during a pass only marks the handle, and the running pass closes it when
 * it returns.
 *
 * A handle must not be used after hsm_logs_close returns (nor after the pass that a close during
 * it was left to). The guard above protects against overlap and re-entry, not against such a use:
 * the library refuses one it sees as an error, but that is not a contract.
 *
 * Every function returns an error instead of throwing or aborting: a panic inside the library is
 * caught at the boundary. Every string it returns is UTF-8, NUL-terminated, and freed with
 * hsm_logs_free.
 *
 * The layouts below are checked against the Rust side when the library builds
 * (hsm-agent-logs-ffi/build.rs): a change here must change both.
 */
#ifndef HSM_AGENT_LOGS_H
#define HSM_AGENT_LOGS_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/* The start type of HsmVector, as the agent's service code names it. */
enum {
    HSM_LOGS_START_AUTOMATIC = 0,
    HSM_LOGS_START_MANUAL = 1,
    HSM_LOGS_START_DISABLED = 2
};

/* What query_state reports of HsmVector. */
typedef struct hsm_logs_service_state_t {
    int32_t exists;     /* non-zero when the service is registered */
    int32_t running;    /* non-zero when it is anything but stopped (pending states included) */
    int32_t start_type; /* HSM_LOGS_START_* */
} hsm_logs_service_state_t;

/* The size of the error buffer each callback may write a NUL-terminated reason into. */
#define HSM_LOGS_ERROR_SIZE 512

/*
 * The agent's service control code, which owns the SCM. Every callback returns 0 on success; on a
 * failure anything else, and it may write why into error (at most error_size bytes, NUL included).
 * They are called only from inside hsm_logs_pass, on its thread, and must not throw.
 */
typedef int32_t (*hsm_logs_query_fn)(void* context, hsm_logs_service_state_t* state, char* error,
                                     size_t error_size);
typedef int32_t (*hsm_logs_action_fn)(void* context, char* error, size_t error_size);
typedef int32_t (*hsm_logs_set_start_fn)(void* context, int32_t start_type, char* error,
                                         size_t error_size);

typedef struct hsm_logs_host_t {
    void* context;                        /* passed back to every callback */
    hsm_logs_query_fn query_state;        /* the state of HsmVector */
    hsm_logs_action_fn start;             /* start it and return once it runs (or failed) */
    hsm_logs_action_fn stop;              /* stop it and return once it stopped (or failed) */
    hsm_logs_set_start_fn set_start_type; /* HSM_LOGS_START_AUTOMATIC or _MANUAL, never _DISABLED */
    hsm_logs_action_fn restart;           /* stop, wait, start */
} hsm_logs_host_t;

typedef struct hsm_logs_t hsm_logs_t;

/*
 * Opens the product logs of this host. layout_json (camelCase):
 *   {"programData": "C:\\ProgramData", "stateDir": "C:\\ProgramData\\HSM\\vector",
 *    "vectorBin": "<agent dir>\\vector\\bin\\vector.exe"}
 * and optionally "policyFile", "deletionPeriodSecs", "retryPeriodSecs", "validateTimeoutSecs".
 * host is copied; its context must outlive the handle. NULL on a failure, with *error set (when
 * error is not NULL) to a string to free with hsm_logs_free.
 */
hsm_logs_t* hsm_logs_open(const char* layout_json, const hsm_logs_host_t* host, char** error);

/*
 * One pass: the policy, the handover file at handover_path (UTF-8; a missing file means nothing
 * was handed over yet), the configuration, the survey, deletion when due, Vector's state. Returns
 * the status JSON (the Linux helper's status format) or NULL with *error set.
 * wall_ms: the agent's wall clock, Unix milliseconds.
 */
char* hsm_logs_pass(hsm_logs_t* logs, const char* handover_path, int64_t wall_ms, char** error);

/*
 * The sensor values one status means, as a JSON array of
 *   {"path": "...", "type": "bool"|"int"|"string", "value": ..., "status": "ok"|"error",
 *    "comment": "..." (optional)}
 * previous_status_json: the status of the pass before (NULL for the first one); the counters are
 * the difference between the two. delivery_json (NULL when the agent fetched nothing yet):
 *   {"wanted": "<version>"|"none", "handedOver": {"version": "...", "atMonoNs": N},
 *    "problem": "why the wanted configuration is not handed over"}
 * all optional; atMonoNs is GetTickCount64() * 1000000 when the file was in place.
 * NULL with *error set on a failure. Needs no handle.
 */
char* hsm_logs_readings(const char* status_json, const char* previous_status_json,
                        const char* delivery_json, char** error);

/*
 * Checks configuration (UTF-8 JSON) as a host configuration, the way hsm_logs_pass reads the
 * handover file, and returns its version; NULL with *error set when a pass would refuse it. The
 * agent checks what it fetched before it hands it over, so a refused answer never replaces the
 * handover in place. Needs no handle.
 */
char* hsm_logs_host_configuration_version(const char* configuration, char** error);

/*
 * The edit of the policy file that allows Vector to read folder (UTF-8; `hsm-agent
 * --allow-logs-folder`, #2118 part 7), the same edit the Linux agent's `--allow-folder` makes.
 * policy_text: the file as it is ("{}" when there is none); program_data: %ProgramData%. Returns
 * JSON, {"folder": "<the folder as a root>", "added": true, "policy": "<the new text>"} or, when a
 * root already covers it, {"folder": "...", "added": false, "coveredBy": "<the root>"}; NULL with
 * *error set when the folder cannot be a root or the file does not parse. Writes nothing. Needs no
 * handle.
 */
char* hsm_logs_allow_read_root(const char* policy_text, const char* program_data, const char* folder,
                               char** error);

/*
 * The edit of the policy file that allows Vector to read the computer's own log (`hsm-agent
 * --allow-system-log`): the channels System and Application in eventLogChannels, whichever is
 * missing. policy_text and program_data as above. Returns the new text, "" when the file allows
 * both already; NULL with *error set when the file does not parse. Writes nothing. Needs no handle.
 */
char* hsm_logs_allow_system_log(const char* policy_text, const char* program_data, char** error);

/*
 * The keys of other products on this host (#2118 part 6a): the same code as the Linux agent's
 * (hsm_linux_probe_logs::product_keys). file_bytes/file_length: the file as read (NULL with 0: an
 * empty file); own_key: the agent's own access key (NULL: none), which the file must not hold.
 * Every message names a line, never a key. Need no handle.
 *
 * hsm_logs_product_keys_parse: the keys to check, {"keys": [{"line": N, "key": "..."}]} (at most
 * 20; the rest of the file is judged by the report).
 *
 * hsm_logs_product_keys_report: report_json is
 *   {"file": "<the file as the sensor names it>", "fileProblem": "why it was not read" (optional),
 *    "answers": [{"line": N, "status": S, "body": "..."} | {"line": N, "error": "no answer: why"}]}
 * ("bodyHex": "<hexadecimal digits>" in place of body for an answer that is not UTF-8)
 * with one answer per key of the parse (GET /api/agent/key with that key as Key). Returns
 * {"value": "<the Other products sensor's value>", "error": true|false, "retrySoon": true|false,
 *  "served": [{"line": N, "product": "<name>"}], "complete": true|false}: served are the keys of
 * the products whose logs the agent ships (the first key of each product that may send logs,
 * #2118 part 6c-2), complete whether the check said something final of every key of the file.
 *
 * hsm_logs_product_keys_add: the file with key added on a line of its own (`hsm-agent
 * --add-product-key`): {"added": true, "line": N, "text": "<the new file>"}, or, when the key is
 * there, {"added": false, "line": N}; NULL with *error set for what is not a key, the agent's own
 * key, a file of 20 keys or one that is not UTF-8. Writes nothing.
 *
 * The answers of parse and add hold keys: hsm_logs_free overwrites a string before freeing it.
 */
char* hsm_logs_product_keys_parse(const char* file_bytes, size_t file_length, const char* own_key, char** error);
char* hsm_logs_product_keys_report(const char* report_json, const char* file_bytes, size_t file_length,
                                   const char* own_key, char** error);
char* hsm_logs_product_keys_add(const char* file_bytes, size_t file_length, const char* key, const char* own_key,
                                char** error);

/*
 * The other products' configurations (#2118 part 6c-2): the Linux agent's rounds
 * (hsm_linux_probe_logs::shipper, the same rules), fetched by the agent with each product's own key
 * (GET /api/agent/log-configuration?platform=windows&as=additional) and handed to hsm_logs_pass in
 * the file additional-configurations.json beside its own handover. The agent's fetch thread calls
 * due and round; its worker calls report. The handle serializes them (a round holds it only while
 * it judges the answers and writes the file, never during a GET), so the two threads may call at
 * once.
 *
 * hsm_logs_shipper_open: handover_dir (UTF-8) is the folder of the own handover; a file there from
 * before a restart is what is in effect until the first round says otherwise. NULL with *error set
 * on a failure.
 *
 * hsm_logs_shipper_due: 1 when a round is due (every 60 s plus up to 15 s of jitter; the first at
 * once), 0 when not or for NULL. The agent also runs one right after every key check.
 *
 * hsm_logs_shipper_round: round_json is
 *   {"served": [{"line": N, "product": "<name>"}], "complete": true|false,
 *    "answers": [{"line": N, "status": S, "body": "..."} | {"line": N, "error": "no answer: why"}]}
 * ("bodyHex": "<hexadecimal digits>" in place of body for an answer that is not UTF-8)
 * with served and complete as hsm_logs_product_keys_report returned them for the file
 * file_bytes/file_length (the keys are read from it by line, never from the JSON) and one answer
 * per served line. Writes or removes the file and returns {"handed": true|false, "log":
 * [{"level": "info"|"warn", "text": "..."}]}: handed when the file changed (the worker then runs a
 * pass), log what the agent's log keeps. No text names a key.
 *
 * hsm_logs_shipper_report: report_json is what hsm_logs_product_keys_report returned (value and
 * error are read), status_json the last pass's status (NULL: none yet). Returns {"value": "...",
 * "error": true|false}: the report with "; <product>: <state>" for each product of the last round.
 *
 * hsm_logs_shipper_close: frees the handle (NULL is ignored); neither thread may use it afterwards.
 */
typedef struct hsm_logs_shipper_t hsm_logs_shipper_t;
hsm_logs_shipper_t* hsm_logs_shipper_open(const char* handover_dir, char** error);
int32_t hsm_logs_shipper_due(hsm_logs_shipper_t* shipper);
char* hsm_logs_shipper_round(hsm_logs_shipper_t* shipper, const char* round_json, const char* file_bytes,
                             size_t file_length, const char* own_key, char** error);
char* hsm_logs_shipper_report(hsm_logs_shipper_t* shipper, const char* report_json, const char* status_json,
                              char** error);
void hsm_logs_shipper_close(hsm_logs_shipper_t* shipper);

/* The sensor table (the golden tests/contracts/product-logs/sensors.json), JSON. */
char* hsm_logs_sensor_table(char** error);

/* Frees a string this library returned, overwriting it first. NULL is ignored. */
void hsm_logs_free(char* text);

/* Closes a handle. NULL is ignored. During a pass on the same handle (a callback, or another
 * thread), the close happens when that pass returns. The handle must not be used afterwards. */
void hsm_logs_close(hsm_logs_t* logs);

#ifdef __cplusplus
}
#endif

#endif /* HSM_AGENT_LOGS_H */
