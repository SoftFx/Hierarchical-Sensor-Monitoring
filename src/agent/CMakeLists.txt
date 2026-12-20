# HSM Agent — an always-on Windows service that hosts the native collector and streams this
# computer's metrics to an HSM server (epic #1167). It links the in-tree collector library.
#
# Target topology:
#   hsm_agent_config  STATIC  the platform-agnostic config.json parser, the interactive-launch
#                             message text (#1559), the retired-port rules and the update commands'
#                             version comparison. Built on EVERY platform so their unit tests run
#                             in any CI lane (no collector / Win32 dep).
#   hsm_agent_paths   STATIC  agent paths + the protected data-dir DACL (#1279; WIN32 only), shared
#                             by the exe and the Windows-only ACL tests.
#   hsm_agent_update  STATIC  the stop / swap / start / health gate / rollback of --update (#2026;
#                             WIN32 only), shared by the exe and its tests.
#   hsm_agent_server_http
#                     STATIC  the WinHTTP client of the agent's own server, TLS only (WIN32 only),
#                             shared by the exe and the Windows-only tests.
#   hsm_agent_vector  STATIC  product logs (#2040; WIN32 only): the lifecycle of the agent's Vector
#                             service, its account and the ACLs under %ProgramData%\HSM.
#   hsm_agent_logs_ffi IMPORTED the shared Rust product logs crate as a static library (cargo).
#   hsm_agent_logs    STATIC  the product logs runtime (#2040 W2 step 5; WIN32 only).
#   hsm_agent_tests   EXE     name-dispatched config unit tests (+ the ACL, service-check, update
#                             and TLS tests on Windows).
#   hsm_agent_vector_tests EXE  the hsm_agent_vector service and state-directory tests.
#   hsm-agent         EXE     the Windows service executable (WIN32 only). Pulls the collector with
#                             the libcurl HTTP transport (HSM_COLLECTOR_HTTP).
cmake_minimum_required(VERSION 3.21)

# Self-contained Windows agent: the downloadable bundle ships a SINGLE hsm-agent.exe with no
# redistributable DLLs, so build the curl HTTP transport against the STATIC vcpkg triplet
# (static curl[ssl]=Schannel + zlib, no libcurl/zlib DLLs) and link the CRT statically below.
# Set the triplet before project() so the vcpkg toolchain (included during project()) picks it up.
# Gate on the host (the Win32 service only builds on Windows) and allow an explicit override.
if(CMAKE_HOST_WIN32 AND NOT DEFINED VCPKG_TARGET_TRIPLET)
    set(VCPKG_TARGET_TRIPLET "x64-windows-static" CACHE STRING "vcpkg triplet for the self-contained agent build")
endif()

project(HsmAgent VERSION 0.11.0 LANGUAGES CXX)

if(MSVC)
    # Static CRT (/MT) to match the static triplet — the exe must run on a clean machine with no VC++
    # redistributable. Applies to the agent, the linked collector subdir, and the portable config lib.
    set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
endif()

option(HSM_AGENT_WERROR "Treat compiler warnings as errors" OFF)
option(HSM_AGENT_BUILD_TESTS "Build the agent unit tests" ON)

function(hsm_agent_set_warnings target)
    if(MSVC)
        target_compile_options(${target} PRIVATE /W4 /permissive-)
        if(HSM_AGENT_WERROR)
            target_compile_options(${target} PRIVATE /WX)
        endif()
    else()
        target_compile_options(${target} PRIVATE -Wall -Wextra -Wpedantic)
        if(HSM_AGENT_WERROR)
            target_compile_options(${target} PRIVATE -Werror)
        endif()
    endif()
endfunction()

# --- Portable config layer + tests (every platform) ----------------------------------------------
# cpu_top.cpp moved to the native collector (#1179): SelectTopN + WindowsCpuSampler now live in
# src/native/collector/src/cpu_top.cpp and are exposed via hsm_collector_enable_top_cpu_sensors.
add_library(hsm_agent_config STATIC src/config.cpp src/launch_hint.cpp src/retired_port.cpp src/version.cpp)
target_include_directories(hsm_agent_config PUBLIC ${CMAKE_CURRENT_SOURCE_DIR}/include)
target_compile_features(hsm_agent_config PUBLIC cxx_std_17)
hsm_agent_set_warnings(hsm_agent_config)

# Agent paths + the protected data-dir DACL (#1279). Win32-only; a library of its own so the ACL tests
# drive the real EnsureDirectories() rather than a copy of it.
if(WIN32)
    add_library(hsm_agent_paths STATIC src/paths.cpp src/dir_acl.cpp src/service/service_sid.cpp)
    target_include_directories(hsm_agent_paths PUBLIC ${CMAKE_CURRENT_SOURCE_DIR}/include)
    target_compile_features(hsm_agent_paths PUBLIC cxx_std_17)
    target_link_libraries(hsm_agent_paths PUBLIC advapi32 shell32 ole32)
    hsm_agent_set_warnings(hsm_agent_paths)

    # Product logs (#2040): the lifecycle of the agent's Vector service (the SCM behind an interface,
    # so the tests use a fake one). Vector's fingerprint and checkpoints are read by the Rust layer
    # (hsm_agent_logs_ffi below).
    find_package(nlohmann_json CONFIG REQUIRED)
    add_library(hsm_agent_vector STATIC
        src/service/vector_service.cpp
        src/service/vector_service_win.cpp
        src/service/vector_state_acl.cpp
        src/service/vector_acl.cpp
        src/service/vector_logs_host.cpp)
    # The C ABI of the shared product logs layer (#2040 W2): its header, for the SCM callbacks
    # (vector_logs_host.cpp); the static library is hsm_agent_logs_ffi below.
    target_include_directories(hsm_agent_vector PUBLIC ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/../probe-linux/hsm-agent-logs-ffi/include)
    target_compile_features(hsm_agent_vector PUBLIC cxx_std_17)
    target_link_libraries(hsm_agent_vector PUBLIC advapi32 hsm_agent_paths PRIVATE nlohmann_json::nlohmann_json)
    hsm_agent_set_warnings(hsm_agent_vector)

    # Product logs (#2040, part W2 step 5): the shared Rust crate (src/probe-linux/hsm-linux-probe-logs
    # and its C ABI hsm-agent-logs-ffi), built by cargo as a static library and linked into
    # hsm-agent.exe: --update ships one exe, so there is no helper beside it.
    #   - Always cargo's release profile (the workspace's: opt-level 2, panic = unwind, which every
    #     entry point's catch_unwind relies on), whatever the C++ configuration.
    #   - The static CRT (+crt-static), as the agent's /MT: the library then asks for libcmt, the CRT
    #     the Release exe links anyway. A Debug exe links libcmtd, so it drops the release CRT's names.
    #   - Only for the msvc target and only for this build (an environment variable, not
    #     .cargo/config.toml): a plain `cargo test` of the workspace is left as it is.
    #   - Its own target dir under the build tree, so it does not rebuild the workspace's target\.
    #   - cargo runs on every build (a no-op when nothing changed): it tracks the Rust sources itself.
    find_program(HSM_CARGO cargo HINTS "$ENV{CARGO_HOME}/bin" "$ENV{USERPROFILE}/.cargo/bin" REQUIRED)
    set(_hsm_logs_workspace ${CMAKE_CURRENT_SOURCE_DIR}/../probe-linux)
    set(_hsm_logs_target_dir ${CMAKE_CURRENT_BINARY_DIR}/cargo)
    set(_hsm_logs_lib ${_hsm_logs_target_dir}/x86_64-pc-windows-msvc/release/hsm_agent_logs_ffi.lib)
    add_custom_target(hsm_agent_logs_ffi_build
        COMMAND ${CMAKE_COMMAND} -E env
            "CARGO_TARGET_X86_64_PC_WINDOWS_MSVC_RUSTFLAGS=-Ctarget-feature=+crt-static"
            ${HSM_CARGO} build --locked --release
                --manifest-path ${_hsm_logs_workspace}/Cargo.toml
                -p hsm-agent-logs-ffi
                --target x86_64-pc-windows-msvc
                --target-dir ${_hsm_logs_target_dir}
        BYPRODUCTS ${_hsm_logs_lib}
        COMMENT "cargo: hsm-agent-logs-ffi (static CRT)"
        VERBATIM USES_TERMINAL)
    add_library(hsm_agent_logs_ffi STATIC IMPORTED GLOBAL)
    set_target_properties(hsm_agent_logs_ffi PROPERTIES
        IMPORTED_LOCATION ${_hsm_logs_lib}
        INTERFACE_INCLUDE_DIRECTORIES ${_hsm_logs_workspace}/hsm-agent-logs-ffi/include)
    # What Rust's std needs (`cargo rustc -- --print native-static-libs`); windows-sys links its own
    # imports (raw-dylib).
    target_link_libraries(hsm_agent_logs_ffi INTERFACE kernel32 ntdll userenv ws2_32 dbghelp
        $<$<CONFIG:Debug>:-NODEFAULTLIB:libcmt.lib>)
    add_dependencies(hsm_agent_logs_ffi hsm_agent_logs_ffi_build)

    # The collector (libcurl HTTP transport): the exe's transport, and the product logs fetch.
    set(HSM_COLLECTOR_HTTP ON CACHE BOOL "Build the libcurl HTTP transport" FORCE)
    add_subdirectory(${CMAKE_CURRENT_SOURCE_DIR}/../native/collector ${CMAKE_CURRENT_BINARY_DIR}/collector)

    # Product logs runtime (part W2 step 5): the worker that fetches the host configuration, hands it
    # over, runs the passes and posts the Product logs sensors.
    add_library(hsm_agent_logs STATIC
        src/logs/product_logs.cpp
        src/logs/product_logs_collector.cpp
        src/logs/product_keys.cpp
        src/logs/other_products.cpp
        src/logs/allow_logs_folder.cpp)
    target_include_directories(hsm_agent_logs PUBLIC ${CMAKE_CURRENT_SOURCE_DIR}/include)
    target_compile_features(hsm_agent_logs PUBLIC cxx_std_17)
    target_link_libraries(hsm_agent_logs PUBLIC hsm_agent_vector hsm_agent_logs_ffi hsm_collector_cpp
        PRIVATE nlohmann_json::nlohmann_json)
    hsm_agent_set_warnings(hsm_agent_logs)
    # The stop / swap / start / health gate / rollback of --update (#2026), a library of its own so
    # the tests drive the real ApplyStagedUpdate on a temp directory through the ServiceControl seam
    # (no real SCM). The commands themselves (--check-update, --update: the download, the config) are
    # update_command.cpp in the exe: they need the HTTP client and the Event Log.
    add_library(hsm_agent_update STATIC src/apply_update.cpp)
    target_link_libraries(hsm_agent_update PUBLIC hsm_agent_paths advapi32)
    hsm_agent_set_warnings(hsm_agent_update)

    # What stands between the server and the binary --update installs (#2026): the version manifest,
    # the certificate policy and the staged file's SHA-256. A library of its own so the tests drive
    # the real checks; the commands that use them (update_command.cpp, in the exe) need the HTTP
    # client and the Event Log.
    add_library(hsm_agent_update_checks STATIC src/update_checks.cpp)
    target_link_libraries(hsm_agent_update_checks PUBLIC hsm_agent_config bcrypt)
    hsm_agent_set_warnings(hsm_agent_update_checks)
endif()

# The WinHTTP client of the agent's own server (the retired-port probe, --check-update / --update).
# Win32-only; a library of its own so the tests drive the real HttpGet: it speaks TLS only (#2033).
if(WIN32)
    add_library(hsm_agent_server_http STATIC src/server_http.cpp)
    target_include_directories(hsm_agent_server_http PUBLIC ${CMAKE_CURRENT_SOURCE_DIR}/include)
    target_compile_features(hsm_agent_server_http PUBLIC cxx_std_17)
    target_link_libraries(hsm_agent_server_http PUBLIC winhttp)
    hsm_agent_set_warnings(hsm_agent_server_http)
endif()

if(HSM_AGENT_BUILD_TESTS)
    enable_testing()
    add_executable(hsm_agent_tests tests/agent_tests.cpp)
    if(WIN32)
        target_sources(hsm_agent_tests PRIVATE src/logging/file_logger.cpp)
        target_link_libraries(hsm_agent_tests PRIVATE hsm_collector_cpp)
    endif()
    target_link_libraries(hsm_agent_tests PRIVATE hsm_agent_config)
    hsm_agent_set_warnings(hsm_agent_tests)

    foreach(name IN ITEMS
            agent_config_minimal_applies_defaults
            agent_config_full_maps_every_field
            agent_config_rejects_blank_access_key
            agent_config_rejects_missing_address
            agent_config_rejects_bad_port
            agent_config_rejects_unknown_transport
            agent_config_rejects_malformed_json
            agent_config_rejects_wrong_typed_field
            agent_config_ignores_unknown_fields
            agent_config_decodes_string_escapes
            agent_config_write_read_roundtrip
            agent_topcpu_config_parses_and_defaults
            agent_topcpu_rejects_bad_config
            agent_product_logs_config_is_off_by_default
            agent_config_retired_update_section_loads
            agent_update_version_judged_with_and_without_downgrade
            agent_sensor_group_flag_maps_names
            agent_launch_hint_message_guides_the_operator
            agent_retired_port_names_only_the_old_two
            agent_retired_port_verdict_follows_the_probes
            agent_retired_port_notices_name_the_fix
            agent_retired_port_watcher_confirms_and_throttles
            agent_retired_port_move_keeps_the_file_as_it_is_now
            agent_install_exit_code_keeps_vector_failures_apart)
        add_test(NAME ${name} COMMAND hsm_agent_tests ${name})
    endforeach()

    # Data-dir DACL tests (#1279) — Win32 security APIs, so Windows only. The read/rewrite test needs
    # an elevated (admin) process because the DACL admits only SYSTEM + Administrators; unelevated it
    # exits 77 and CTest reports it as skipped. GitHub's windows runners are elevated, so CI runs it.
    if(WIN32)
        target_link_libraries(hsm_agent_tests PRIVATE hsm_agent_paths hsm_agent_server_http ws2_32)
        foreach(name IN ITEMS
                agent_dir_acl_is_protected_system_and_admins_only
                agent_dir_acl_admin_reads_and_rewrites_config
                agent_config_rewrite_replaces_planted_temp_file
                agent_dir_acl_refuses_reparse_points
                agent_log_rolls_to_a_name_vector_reads
                agent_service_binary_path_names_the_exe
                agent_server_http_speaks_tls_only
                agent_update_paths_follow_running_exe
                agent_update_start_removes_what_is_not_held)
            add_test(NAME ${name} COMMAND hsm_agent_tests ${name})
            set_tests_properties(${name} PROPERTIES SKIP_RETURN_CODE 77)
        endforeach()

        # The stop / swap / start / health gate / rollback of --update (#2026), on a temp directory
        # with a fake ServiceControl, and the reading of a real service's registration from the SCM
        # (looked at only). The checks on the binary it installs (update_checks) are driven as they are.
        # Either of the two on how the service's process is opened skips (77) on a token that cannot
        # show its case.
        target_link_libraries(hsm_agent_tests PRIVATE hsm_agent_update hsm_agent_update_checks)
        foreach(name IN ITEMS
                agent_update_reads_a_real_service_registration
                agent_update_privilege_is_switched_on_for_a_moment
                agent_update_process_the_dacl_refuses_is_opened_by_privilege
                agent_update_one_update_at_a_time
                agent_update_manifest_needs_a_version_and_a_hash
                agent_update_certificate_is_checked_unless_accepted
                agent_update_staged_binary_is_hashed_and_removed_on_a_mismatch
                agent_apply_update_swaps_and_starts_the_new_binary
                agent_apply_update_nothing_staged_changes_nothing
                agent_apply_update_service_not_stopped_keeps_binary
                agent_apply_update_rename_failure_starts_old_binary
                agent_apply_update_failed_start_rolls_back
                agent_apply_update_health_gate_rolls_back
                agent_apply_update_retries_start_after_rollback
                agent_apply_update_refuses_another_binary
                agent_apply_update_unstoppable_new_binary_is_not_reported_as_rolled_back
                agent_apply_update_failed_binary_that_cannot_be_moved_aside_is_overwritten
                agent_apply_update_stopped_before_is_stopped_again
                agent_apply_update_started_again_by_something_else_is_restarted
                agent_apply_update_rollback_on_a_stopped_service_starts_nothing
                agent_apply_update_previous_version_not_running_is_not_rolled_back
                agent_apply_update_previous_version_still_starting_is_said_so
                agent_apply_update_unreadable_state_changes_nothing)
            add_test(NAME ${name} COMMAND hsm_agent_tests ${name})
            set_tests_properties(${name} PROPERTIES SKIP_RETURN_CODE 77)
        endforeach()

        # Product logs (#2040): its own executable, so the suites of the agent's other features stay apart.
        add_executable(hsm_agent_vector_tests tests/vector_tests.cpp)
        target_link_libraries(hsm_agent_vector_tests PRIVATE hsm_agent_vector)
        hsm_agent_set_warnings(hsm_agent_vector_tests)
        foreach(name IN ITEMS
                vector_service_spec_is_the_agents_own
                vector_service_fresh_install_registers_without_starting
                vector_service_update_stops_replaces_and_restarts
                vector_service_update_of_stopped_service_does_not_start_it
                vector_service_update_converts_a_localsystem_vector
                vector_service_failed_stop_replaces_nothing
                vector_service_failed_update_starts_vector_again
                vector_service_bundle_without_vector
                vector_service_reinstall_registers_installed_vector
                vector_service_uninstall_removes_all_but_data
                vector_service_reconfigure_opens_with_the_rights_it_needs
                vector_service_interrupted_swap_keeps_the_previous_vector
                vector_service_uninstall_deletes_the_folder_the_service_ran_from
                vector_service_folder_comes_from_the_service_command_line
                vector_service_state_dir_comes_from_the_known_folder
                vector_service_stopped_automatic_service_is_started_after_the_update
                vector_service_disabled_running_service_is_not_started_after_the_update
                vector_service_killed_update_is_finished_by_the_next_install
                vector_service_unsafe_state_dir_leaves_vector_stopped_and_disabled
                vector_service_interrupted_swap_is_undone_before_looking_for_vector
                vector_service_stop_waits_out_pending_states
                vector_service_stop_polls_a_process_it_cannot_open
                vector_service_swap_waits_out_a_transient_lock
                vector_service_swap_gives_up_on_a_lasting_lock
                vector_service_swap_does_not_retry_other_errors
                vector_service_swap_waits_for_a_real_handle
                vector_state_refuses_a_root_owned_by_another_account
                vector_state_refuses_reparse_points_at_every_level
                vector_state_refuses_an_entry_owned_by_another_account
                vector_state_is_rebuilt_when_others_could_add_to_it
                vector_state_refuses_what_others_could_change
                vector_state_skips_entries_that_vanish
                vector_state_refuses_hard_links
                vector_state_leaves_the_local_folder_content_alone
                vector_state_children_inherit_its_aces
                vector_state_is_hardened)
            add_test(NAME ${name} COMMAND hsm_agent_vector_tests ${name})
            set_tests_properties(${name} PROPERTIES SKIP_RETURN_CODE 77)
        endforeach()
        # Product logs, part W2 step 4 (#2040): Vector's account, the ACLs under %ProgramData%\HSM and the
        # SCM callbacks of the shared Rust layer. Unelevated: this process's account stands in for
        # Administrators; the elevated runs are vector_state_is_hardened and tests/product_logs_smoke.ps1.
        add_executable(hsm_agent_vector_acl_tests tests/vector_acl_tests.cpp)
        target_link_libraries(hsm_agent_vector_acl_tests PRIVATE hsm_agent_vector)
        hsm_agent_set_warnings(hsm_agent_vector_acl_tests)
        foreach(name IN ITEMS
                vector_acl_sddl_is_exactly_the_documented_aces
                vector_acl_zone_of_names_the_folders
                vector_acl_service_sid_is_the_virtual_accounts
                vector_acl_policy_example_is_the_windows_defaults
                vector_acl_logs_root_lets_accounts_create_only_their_own_folders
                vector_zones_get_their_own_grants
                vector_logs_root_is_secured_and_released
                vector_policy_file_is_written_once_with_its_security
                vector_policy_prepare_needs_elevation
                vector_read_root_grant_is_added_to_the_folders_dacls
                vector_policy_file_is_replaced_with_its_security
                vector_logs_host_queries_the_service
                vector_logs_host_starts_and_waits_until_it_runs
                vector_logs_host_stops_restarts_and_sets_the_start_type
                vector_logs_host_never_overruns_or_throws)
            add_test(NAME ${name} COMMAND hsm_agent_vector_acl_tests ${name})
            set_tests_properties(${name} PROPERTIES SKIP_RETURN_CODE 77)
        endforeach()

        # Product logs, part W2 step 5 (#2040): the runtime over the real Rust library (fetch, handover,
        # passes, readings, sensors), unelevated.
        add_executable(hsm_agent_logs_tests tests/product_logs_tests.cpp)
        target_link_libraries(hsm_agent_logs_tests PRIVATE hsm_agent_logs nlohmann_json::nlohmann_json ws2_32)
        # The collector's loopback HTTP server (tests/http_capture_server.hpp) and the golden files.
        target_include_directories(hsm_agent_logs_tests PRIVATE ${CMAKE_CURRENT_SOURCE_DIR}/../native/collector/tests)
        target_compile_definitions(hsm_agent_logs_tests PRIVATE
            HSM_REPO_ROOT="${CMAKE_CURRENT_SOURCE_DIR}/../.." _WINSOCK_DEPRECATED_NO_WARNINGS)
        hsm_agent_set_warnings(hsm_agent_logs_tests)
        foreach(name IN ITEMS
                product_logs_directive_is_parsed_and_debounced
                product_logs_failed_fetch_keeps_what_is_in_effect_and_backs_off
                product_logs_not_modified_counts_only_when_the_handover_holds_the_version
                product_logs_nothing_hands_over_the_empty_configuration
                product_logs_fetch_through_the_collector_against_a_fake_server
                product_logs_handover_write_is_atomic
                product_logs_delivery_json_is_what_the_library_reads
                product_logs_sensor_table_is_the_golden
                product_logs_sensors_register_from_the_table
                product_logs_failed_post_keeps_its_counter_increments
                product_logs_pass_log_names_every_undelivered_file_deleted
                product_logs_pass_log_names_every_read_position_folder_removed
                product_logs_worker_runs_passes_and_posts_the_sensors
                product_logs_worker_posts_after_a_pass_that_took_time
                product_logs_worker_prepares_only_while_vector_is_stopped
                product_logs_disabled_runs_nothing
                product_logs_library_error_is_reported_not_thrown
                product_logs_allow_folder_edits_the_policy_and_grants_vector
                product_keys_are_parsed_reported_and_added_without_a_key
                product_keys_check_through_a_collector_against_a_fake_server
                product_keys_are_checked_at_start_hourly_and_on_change
                product_keys_add_writes_the_file_through_a_temporary_one
                product_keys_worker_posts_other_products
                other_products_are_fetched_with_their_own_keys_and_handed_to_the_pass
                other_products_worker_runs_a_pass_when_they_are_handed_over)
            add_test(NAME ${name} COMMAND hsm_agent_logs_tests ${name})
            set_tests_properties(${name} PROPERTIES TIMEOUT 120)
        endforeach()

        # The driver of tests/product_logs_smoke.ps1 (not a test itself, not shipped).
        add_executable(hsm_agent_vector_smoke_tool tests/vector_smoke_tool.cpp)
        target_link_libraries(hsm_agent_vector_smoke_tool PRIVATE hsm_agent_vector)
        hsm_agent_set_warnings(hsm_agent_vector_smoke_tool)
    endif()
endif()

# --- Windows service executable ------------------------------------------------------------------
if(WIN32)
    # The agent must reach a real server, so the collector (added above) is built with the libcurl
    # HTTP transport.

    # Regenerate build_timestamp.cpp on every build so --version always shows the real build time.
    # Using add_custom_target(ALL) ensures the cmake script runs each time; writing a new file
    # (timestamp always changes) forces recompilation of that one translation unit.
    set(TIMESTAMP_CPP "${CMAKE_CURRENT_BINARY_DIR}/build_timestamp.cpp")
    add_custom_target(hsm_agent_timestamp ALL
        COMMAND ${CMAKE_COMMAND}
            -DOUTPUT=${TIMESTAMP_CPP}
            -P ${CMAKE_CURRENT_SOURCE_DIR}/cmake/gen_timestamp.cmake
        COMMENT "Generating build timestamp"
        VERBATIM
    )
    # Create a placeholder so cmake doesn't error on the missing source before the first build.
    if(NOT EXISTS "${TIMESTAMP_CPP}")
        file(WRITE "${TIMESTAMP_CPP}" "namespace hsm { namespace agent { const char* BuildTimestamp() { return \"(unknown)\"; } } }\n")
    endif()
    set_source_files_properties("${TIMESTAMP_CPP}" PROPERTIES GENERATED TRUE)

    add_executable(hsm-agent
        src/main.cpp
        src/agent_runtime.cpp
        src/update_command.cpp
        src/logging/file_logger.cpp
        src/logging/agent_logger.cpp
        src/service/event_log.cpp
        src/service/service_install.cpp
        src/service/windows_service.cpp
        "${TIMESTAMP_CPP}"
    )
    target_link_libraries(hsm-agent PRIVATE hsm_agent_vector hsm_agent_logs)
    add_dependencies(hsm-agent hsm_agent_timestamp)
    # hsm_agent_server_http: requests to the agent's own server, the retired-port probe (#1655) and
    # --check-update / --update (#2026), over TLS only;
    # hsm_agent_update_checks: what --update checks the binary against, and how it is staged (#2026);
    # user32: the interactive-launch message box + window-station check (#1559)
    target_link_libraries(hsm-agent PRIVATE hsm_agent_config hsm_agent_paths hsm_agent_update hsm_agent_update_checks hsm_agent_server_http hsm_collector_cpp advapi32 user32)
    target_compile_features(hsm-agent PRIVATE cxx_std_17)
    target_compile_definitions(hsm-agent PRIVATE HSM_AGENT_VERSION="${PROJECT_VERSION}")
    hsm_agent_set_warnings(hsm-agent)

    # After every build, copy the exe into packaging/ so that folder stays a ready-to-run bundle.
    add_custom_command(TARGET hsm-agent POST_BUILD
        COMMAND ${CMAKE_COMMAND} -E copy_if_different
            "$<TARGET_FILE:hsm-agent>"
            "${CMAKE_CURRENT_SOURCE_DIR}/packaging/hsm-agent.exe"
        COMMENT "Copying hsm-agent.exe -> src/agent/packaging/"
    )
endif()
