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
#   hsm_agent_tests   EXE     name-dispatched config unit tests (+ the ACL, service-check, update
#                             and TLS tests on Windows).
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

project(HsmAgent VERSION 0.6.8 LANGUAGES CXX)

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
    add_library(hsm_agent_paths STATIC src/paths.cpp src/dir_acl.cpp)
    target_include_directories(hsm_agent_paths PUBLIC ${CMAKE_CURRENT_SOURCE_DIR}/include)
    target_compile_features(hsm_agent_paths PUBLIC cxx_std_17)
    target_link_libraries(hsm_agent_paths PUBLIC advapi32)
    hsm_agent_set_warnings(hsm_agent_paths)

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
            agent_config_retired_update_section_loads
            agent_update_version_judged_with_and_without_downgrade
            agent_sensor_group_flag_maps_names
            agent_sensor_group_directive_is_saved_where_the_run_was_loaded_from
            agent_launch_hint_message_guides_the_operator
            agent_retired_port_names_only_the_old_two
            agent_retired_port_verdict_follows_the_probes
            agent_retired_port_notices_name_the_fix
            agent_retired_port_watcher_confirms_and_throttles
            agent_retired_port_move_keeps_the_file_as_it_is_now)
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
    endif()
endif()

# --- Windows service executable ------------------------------------------------------------------
if(WIN32)
    # The agent must reach a real server, so the collector is built with the libcurl HTTP transport.
    set(HSM_COLLECTOR_HTTP ON CACHE BOOL "Build the libcurl HTTP transport" FORCE)
    add_subdirectory(${CMAKE_CURRENT_SOURCE_DIR}/../native/collector ${CMAKE_CURRENT_BINARY_DIR}/collector)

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
