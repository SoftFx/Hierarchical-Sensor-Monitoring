# 3.21 (matches CMakePresets.json) so PROJECT_IS_TOP_LEVEL is always defined — it gates the
# install/example defaults below and is only auto-set from 3.21.
cmake_minimum_required(VERSION 3.21)

# Table sensors (#1848): declared before project() so that, in a vcpkg manifest build, turning it on
# also turns on the manifest feature "tables" (zstd, zlib) that vcpkg installs at project(). A build
# with tables OFF resolves neither. See the option's block below for what it builds.
option(HSM_COLLECTOR_TABLES "Build table sensor support (needs zstd and zlib)" OFF)
if(HSM_COLLECTOR_TABLES AND NOT "tables" IN_LIST VCPKG_MANIFEST_FEATURES)
    list(APPEND VCPKG_MANIFEST_FEATURES "tables")
endif()

# VERSION tracks the C ABI semver (HSM_COLLECTOR_VERSION_* in include/hsm_collector/hsm_collector.h);
# keep the two in sync. It feeds the find_package(hsm_collector x.y) version check (#1100).
project(HsmCollectorNative VERSION 0.21.0 LANGUAGES CXX)

# ---------------------------------------------------------------------------
# Target topology (epic #1093 / issue #1095 §1 — "core lib / C ABI lib / C++
# wrapper / tests"):
#
#   hsm_collector_core  STATIC    the implementation AND the extern "C" ABI
#                                 symbols. The internal C++ core and the C
#                                 boundary currently share one translation
#                                 unit; splitting them into separate compiled
#                                 libraries waits until the ABI surface settles
#                                 across the rest of the #1095 wave (state
#                                 machine, options struct, logging) so we do
#                                 not edit both halves of a split five times.
#                                 Tracked in the spike journal.
#   hsm_collector_cpp   INTERFACE the header-only C++ wrapper (hsm_collector.hpp)
#                                 over the C ABI; links the core.
#   hsm_collector_tests EXE       the cross-language conformance driver plus the
#                                 native C-ABI / validation regression tests.
# ---------------------------------------------------------------------------

# std::thread / std::condition_variable need an explicit pthread link on POSIX
# toolchains (gcc without -pthread links but may crash at runtime).
find_package(Threads REQUIRED)

# Standard install layout (CMAKE_INSTALL_INCLUDEDIR/LIBDIR/...). Included early because the
# target include dirs below reference CMAKE_INSTALL_INCLUDEDIR for their $<INSTALL_INTERFACE:>.
include(GNUInstallDirs)

# Whether to emit install()/find_package() rules (#1100). On by default only for a top-level build
# so an add_subdirectory() consumer is not forced to install the collector. PROJECT_IS_TOP_LEVEL is
# guaranteed defined by the 3.21 minimum above.
set(_hsm_default_install ${PROJECT_IS_TOP_LEVEL})
option(HSM_COLLECTOR_INSTALL "Generate install + find_package package for the native collector" ${_hsm_default_install})

# Build the in-tree console example (#1100). Defaults to the install setting.
option(HSM_COLLECTOR_BUILD_EXAMPLES "Build the native collector example apps" ${_hsm_default_install})

# Build the test/conformance binary (#1100). Off for package builds (Conan/vcpkg) and
# add_subdirectory consumers, which want only the library.
option(HSM_COLLECTOR_BUILD_TESTS "Build the native collector test + conformance binary" ${_hsm_default_install})

# Build the micro-benchmark (#1101). OFF by default — only the scheduled
# native-collector-benchmark lane turns it on; it is not part of the normal
# build/test matrix.
option(HSM_COLLECTOR_BUILD_BENCH "Build the native collector enqueue-throughput benchmark" OFF)

# Treat warnings as errors (off by default so local dev is not blocked; CI
# turns it on). The corpus + unit tests must build warning-clean under it.
option(HSM_COLLECTOR_WERROR "Treat compiler warnings as errors" OFF)

# Build with a sanitizer: "address" (ASan+UBSan) or "thread" (TSan). Empty =
# none. Driven by the CMakePresets asan/tsan presets and the sanitized CI lane.
# MSVC supports only address; clang/gcc support both.
set(HSM_COLLECTOR_SANITIZER "" CACHE STRING "Sanitizer: address, thread, or empty")
set_property(CACHE HSM_COLLECTOR_SANITIZER PROPERTY STRINGS "" "address" "thread")

# Warning flags shared by every first-party target we compile.
function(hsm_collector_set_warnings target)
    if(MSVC)
        target_compile_options(${target} PRIVATE /W4 /permissive-)
        if(HSM_COLLECTOR_WERROR)
            target_compile_options(${target} PRIVATE /WX)
        endif()
    else()
        target_compile_options(${target} PRIVATE -Wall -Wextra -Wpedantic)
        if(HSM_COLLECTOR_WERROR)
            target_compile_options(${target} PRIVATE -Werror)
        endif()
    endif()
endfunction()

# Apply the selected sanitizer to a first-party target (compile + link).
function(hsm_collector_apply_sanitizer target)
    if(HSM_COLLECTOR_SANITIZER STREQUAL "")
        return()
    endif()

    if(MSVC)
        if(NOT HSM_COLLECTOR_SANITIZER STREQUAL "address")
            message(FATAL_ERROR "MSVC supports only the address sanitizer (got '${HSM_COLLECTOR_SANITIZER}')")
        endif()
        target_compile_options(${target} PRIVATE /fsanitize=address)
    else()
        if(HSM_COLLECTOR_SANITIZER STREQUAL "address")
            set(flags -fsanitize=address,undefined -fno-sanitize-recover=all)
        elseif(HSM_COLLECTOR_SANITIZER STREQUAL "thread")
            set(flags -fsanitize=thread)
        else()
            message(FATAL_ERROR "Unknown HSM_COLLECTOR_SANITIZER '${HSM_COLLECTOR_SANITIZER}' (use address or thread)")
        endif()
        target_compile_options(${target} PRIVATE ${flags} -fno-omit-frame-pointer -g)
        target_link_options(${target} PRIVATE ${flags})
    endif()
endfunction()

add_library(hsm_collector_core STATIC
    src/hsm_collector.cpp
    src/cpu_top.cpp                              # per-process CPU sampling (#1179; SelectTopN portable, WindowsCpuSampler #if _WIN32)
    src/network_speed.cpp                        # per-interface network speed (#1189; WindowsNetworkSampler #if _WIN32)
    src/tcp_connection_stats.cpp                 # TCP connection failure rate sampler (WindowsTcpFailureSampler #if _WIN32)
    src/windows_info.cpp                          # Windows OS-info readers (#1189 follow-up; ReadWindowsInfo #if _WIN32)
    src/proc_metrics.cpp                         # portable /proc parsers + delta math (#1414; no OS reads)
    src/platform/hsm_linux_metric_sources.cpp    # self-guarded #if __linux__ (#1414)
    src/platform/hsm_windows_metric_sources.cpp  # self-guarded #if _WIN32 (#1164)
    # Table sensors (#1848): the C ABI, the sensors, their buffers and the pipeline exist in every
    # build; without HSM_COLLECTOR_TABLES every table sensor is Unavailable (no block writer).
    src/tables/hsm_table_pipeline.cpp
    src/tables/hsm_table_row_buffer.cpp
    src/tables/hsm_table_schema.cpp
    # Large files (#1887): the C ABI and the watches exist in every build; the uploads need
    # HSM_COLLECTOR_LARGE_FILES (below).
    src/large_files/hsm_large_files.cpp
)

# Windows live metric readers (#1164) link PDH (perf counters) + Win32.
# Network speed uses GetIfTable2 from iphlpapi (#1189).
# iphlpapi is PUBLIC: GetIfTable2/FreeMibTable are called from network_speed.cpp whose object
# is pulled into the static lib; Conan/vcpkg consumers must link iphlpapi to resolve them.
# pdh stays PRIVATE: it is only used when the live metric-source factory is active (no-op
# default), so the pdh object files are not linked into typical consumers.
if(WIN32)
    target_link_libraries(hsm_collector_core PUBLIC iphlpapi)
    target_link_libraries(hsm_collector_core PRIVATE pdh)
    # GetIfTable2 / MIB_IF_TABLE2 require NTDDI_VERSION >= Vista. Set Windows 10 target so
    # all modern Win32 APIs are available without per-file version guard hacks.
    target_compile_definitions(hsm_collector_core PRIVATE
        _WIN32_WINNT=0x0A00
        NTDDI_VERSION=0x0A000000
    )
endif()

target_include_directories(hsm_collector_core
    PUBLIC
        $<BUILD_INTERFACE:${CMAKE_CURRENT_SOURCE_DIR}/include>
        $<INSTALL_INTERFACE:${CMAKE_INSTALL_INCLUDEDIR}>
)

target_compile_features(hsm_collector_core PUBLIC cxx_std_17)

target_link_libraries(hsm_collector_core PUBLIC Threads::Threads)

hsm_collector_set_warnings(hsm_collector_core)
hsm_collector_apply_sanitizer(hsm_collector_core)

# Bar statistics are part of the byte-identical wire contract with the managed collector (#1509:
# the Welford StdDev, the weighted mean). RyuJIT never fuses a*b+c into one FMA, so the native
# build must not either: GCC/Clang may contract by default on FMA-capable targets (e.g. aarch64),
# which changes the last bits and with them the posted text. MSVC /fp:precise does not contract.
if(NOT MSVC)
    target_compile_options(hsm_collector_core PRIVATE -ffp-contract=off)
endif()

# libcurl HTTP transport (#1096 §12). Opt-in so the serialization/behavior build and the existing
# CI lanes need no curl/vcpkg; the dedicated HTTP lane sets it ON (vcpkg.json provides
# curl[ssl,websockets] — Schannel on Windows, OpenSSL elsewhere). curl headers are SYSTEM so the
# -Werror gate ignores them; only hsm_http_transport.cpp and hsm_ws_connection.cpp include
# <curl/curl.h>.
option(HSM_COLLECTOR_HTTP "Build the libcurl HTTP transport" OFF)
if(HSM_COLLECTOR_HTTP)
    find_package(CURL REQUIRED)
    # The session transport reads the server's JSON frames (hello, acks) with nlohmann/json: the
    # collector carries no parser of its own for bytes that come off the network. Header-only and
    # private, so it adds nothing to what a consumer of the built library links.
    find_package(nlohmann_json REQUIRED)
    get_target_property(HSM_NLOHMANN_JSON_INCLUDES nlohmann_json::nlohmann_json INTERFACE_INCLUDE_DIRECTORIES)
    target_sources(hsm_collector_core PRIVATE src/hsm_http_transport.cpp src/hsm_ws_connection.cpp src/hsm_session_transport.cpp
        src/hsm_acked_binary_link.cpp) # the second connection of a session (#1848)
    target_include_directories(hsm_collector_core SYSTEM PRIVATE ${HSM_NLOHMANN_JSON_INCLUDES})
    target_compile_definitions(hsm_collector_core PRIVATE HSM_COLLECTOR_HTTP=1)
    target_link_libraries(hsm_collector_core PRIVATE CURL::libcurl)
    target_include_directories(hsm_collector_core SYSTEM PRIVATE ${CURL_INCLUDE_DIRS})
    if(WIN32)
        # The WebSocket connection waits on its socket with select(). The collector core now uses
        # it (session transport), so every consumer of the static core links Winsock; a libcurl
        # DLL does not bring it along.
        target_link_libraries(hsm_collector_core PUBLIC ws2_32)
    endif()
endif()

# Table sensors (#1848, epic #1842). Opt-in so the agent, the probe and every existing consumer build
# exactly as before, with no new dependency; the vcpkg feature `tables` and the Conan option `tables`
# turn it on. The block writer compresses with libzstd and checksums with zlib's crc32_z (the block's
# own layout is written in src/tables/). Both are private to the static core, which still propagates
# them to a consumer's link (as $<LINK_ONLY:>), so hsm_collectorConfig re-finds them. Delivery of the
# blocks will need the session transport (HSM_COLLECTOR_HTTP); the writer itself does not.
# (The option itself is declared above project().)
set(HSM_COLLECTOR_ZSTD_PKGCONFIG OFF)
if(HSM_COLLECTOR_TABLES)
    # vcpkg and zstd's own CMake build ship a package config; a distribution package may ship only
    # libzstd.pc (Debian's libzstd-dev), so fall back to pkg-config.
    find_package(zstd CONFIG QUIET)
    if(TARGET zstd::libzstd)
        set(HSM_ZSTD_TARGET zstd::libzstd)
    elseif(TARGET zstd::libzstd_shared)
        set(HSM_ZSTD_TARGET zstd::libzstd_shared)
    elseif(TARGET zstd::libzstd_static)
        set(HSM_ZSTD_TARGET zstd::libzstd_static)
    else()
        find_package(PkgConfig REQUIRED)
        pkg_check_modules(HSM_ZSTD REQUIRED IMPORTED_TARGET GLOBAL libzstd)
        set(HSM_ZSTD_TARGET PkgConfig::HSM_ZSTD)
        set(HSM_COLLECTOR_ZSTD_PKGCONFIG ON)
    endif()
    find_package(ZLIB REQUIRED)
    message(STATUS "hsm_collector: table sensors ON (zstd: ${HSM_ZSTD_TARGET}, zlib ${ZLIB_VERSION_STRING})")

    target_sources(hsm_collector_core PRIVATE
        src/tables/hsm_table_block_writer.cpp
    )
    # The table connection of the collector session (#1848 part 4): blocks reach a server only with
    # the session transport, so only a build that has it delivers them.
    if(HSM_COLLECTOR_HTTP)
        target_sources(hsm_collector_core PRIVATE src/tables/hsm_session_table_channel.cpp)
    endif()
    target_compile_definitions(hsm_collector_core PRIVATE HSM_COLLECTOR_TABLES=1)
    target_link_libraries(hsm_collector_core PRIVATE ${HSM_ZSTD_TARGET} ZLIB::ZLIB)
endif()

# Large file values (#1887, ADR-0022): files uploaded in pieces on the file connection of the collector
# session. They need the session (HSM_COLLECTOR_HTTP) and zstd and zlib's crc32_z (HSM_COLLECTOR_TABLES);
# SHA-256 comes from the system on Windows (CNG, bcrypt) and from OpenSSL's libcrypto elsewhere, which
# libcurl[ssl] already brings into the process there. Without both options the C ABI of large files
# exists and every watch or file is UNAVAILABLE.
set(HSM_COLLECTOR_LARGE_FILES OFF)
if(HSM_COLLECTOR_HTTP AND HSM_COLLECTOR_TABLES)
    set(HSM_COLLECTOR_LARGE_FILES ON)
    target_sources(hsm_collector_core PRIVATE
        src/large_files/hsm_sha256.cpp
        src/large_files/hsm_file_connection.cpp
        src/large_files/hsm_large_file_platform.cpp
        src/large_files/hsm_large_file_state.cpp
    )
    target_compile_definitions(hsm_collector_core PRIVATE HSM_COLLECTOR_LARGE_FILES=1)
    if(WIN32)
        # CNG for SHA-256; the known folder of the default data folder (shell32, ole32).
        target_link_libraries(hsm_collector_core PUBLIC bcrypt shell32 ole32)
    else()
        find_package(OpenSSL REQUIRED COMPONENTS Crypto)
        target_link_libraries(hsm_collector_core PRIVATE OpenSSL::Crypto)
    endif()
endif()

# Header-only C++ RAII wrapper over the C ABI.
add_library(hsm_collector_cpp INTERFACE)

target_include_directories(hsm_collector_cpp
    INTERFACE
        $<BUILD_INTERFACE:${CMAKE_CURRENT_SOURCE_DIR}/include>
        $<INSTALL_INTERFACE:${CMAKE_INSTALL_INCLUDEDIR}>
)

target_link_libraries(hsm_collector_cpp INTERFACE hsm_collector_core)

target_compile_features(hsm_collector_cpp INTERFACE cxx_std_17)

# ---------------------------------------------------------------------------
# Packaging (#1100): CMake install + find_package(hsm_collector) consumer
# config (the baseline that satisfies native consumers and the standalone
# example's clean-build proof). The Conan recipe (conanfile.py) and the vcpkg
# overlay port (vcpkg-port/) build on top of these install rules. NuGet native
# assets were intentionally dropped (no mixed .NET/native consumer).
# ---------------------------------------------------------------------------
if(HSM_COLLECTOR_INSTALL)
    include(CMakePackageConfigHelpers)

    install(TARGETS hsm_collector_core hsm_collector_cpp
        EXPORT hsm_collectorTargets
        ARCHIVE DESTINATION ${CMAKE_INSTALL_LIBDIR}
        LIBRARY DESTINATION ${CMAKE_INSTALL_LIBDIR}
        RUNTIME DESTINATION ${CMAKE_INSTALL_BINDIR}
    )

    install(DIRECTORY ${CMAKE_CURRENT_SOURCE_DIR}/include/hsm_collector
        DESTINATION ${CMAKE_INSTALL_INCLUDEDIR}
    )

    set(HSM_COLLECTOR_INSTALL_CMAKEDIR ${CMAKE_INSTALL_LIBDIR}/cmake/hsm_collector)

    install(EXPORT hsm_collectorTargets
        FILE hsm_collectorTargets.cmake
        NAMESPACE hsm_collector::
        DESTINATION ${HSM_COLLECTOR_INSTALL_CMAKEDIR}
    )

    configure_package_config_file(
        ${CMAKE_CURRENT_SOURCE_DIR}/cmake/hsm_collectorConfig.cmake.in
        ${CMAKE_CURRENT_BINARY_DIR}/hsm_collectorConfig.cmake
        INSTALL_DESTINATION ${HSM_COLLECTOR_INSTALL_CMAKEDIR}
    )
    write_basic_package_version_file(
        ${CMAKE_CURRENT_BINARY_DIR}/hsm_collectorConfigVersion.cmake
        VERSION ${PROJECT_VERSION}
        COMPATIBILITY SameMajorVersion
    )
    install(FILES
        ${CMAKE_CURRENT_BINARY_DIR}/hsm_collectorConfig.cmake
        ${CMAKE_CURRENT_BINARY_DIR}/hsm_collectorConfigVersion.cmake
        DESTINATION ${HSM_COLLECTOR_INSTALL_CMAKEDIR}
    )
endif()

# In-tree console example. The standalone find_package consumer lives under
# examples/console/standalone and is built separately against the installed package (CI lane).
if(HSM_COLLECTOR_BUILD_EXAMPLES)
    add_subdirectory(examples/console)
    # The server-monitor example POSTs to a real server, so it needs the libcurl transport.
    if(HSM_COLLECTOR_HTTP)
        add_subdirectory(examples/server-monitor)
        # The crypto-monitor value-source plugin example fetches quotes via libcurl.
        add_subdirectory(examples/crypto-monitor)
        # The windows-monitor example uses the Windows PDH live readers — Windows only.
        if(WIN32)
            add_subdirectory(examples/windows-monitor)
        endif()
    endif()
endif()

# Enqueue-throughput micro-benchmark (#1101). Gated OFF; the scheduled benchmark lane builds it.
if(HSM_COLLECTOR_BUILD_BENCH)
    add_executable(hsm_collector_bench bench/hsm_collector_bench.cpp)
    target_link_libraries(hsm_collector_bench PRIVATE hsm_collector_cpp)
    hsm_collector_set_warnings(hsm_collector_bench)
    hsm_collector_apply_sanitizer(hsm_collector_bench)
    if(WIN32)
        target_link_libraries(hsm_collector_bench PRIVATE psapi)
    endif()
    # The table add path (#1848) is measured in the tables build, through the internal test seams.
    if(HSM_COLLECTOR_TABLES)
        target_compile_definitions(hsm_collector_bench PRIVATE HSM_COLLECTOR_TABLES=1)
    endif()
endif()

# The test/conformance binary and its ctest registrations (gated so package/consumer builds skip
# them). The body below is intentionally left un-indented to keep the guard a minimal diff.
if(HSM_COLLECTOR_BUILD_TESTS)

add_executable(hsm_collector_tests
    tests/hsm_collector_tests.cpp
    tests/hsm_table_pipeline_tests.cpp  # table sensors (#1848); the parts that need zstd are #if HSM_COLLECTOR_TABLES
    tests/hsm_large_file_tests.cpp      # large files (#1887); the parts that need the file connection are #if HSM_COLLECTOR_LARGE_FILES
)
if(HSM_COLLECTOR_LARGE_FILES)
    target_compile_definitions(hsm_collector_tests PRIVATE HSM_COLLECTOR_LARGE_FILES=1)
    # The file connection against the scripted file side of tests/ws_test_server.hpp (#1887).
    target_sources(hsm_collector_tests PRIVATE tests/hsm_file_connection_tests.cpp
        tests/hsm_large_file_upload_tests.cpp) # the uploads end to end through the C ABI
endif()

target_link_libraries(hsm_collector_tests PRIVATE hsm_collector_core)

hsm_collector_set_warnings(hsm_collector_tests)
hsm_collector_apply_sanitizer(hsm_collector_tests)

# The HTTP-transport E2E test compiles only in the HTTP build (it needs the transport + the
# in-proc capture server). The define gates the #ifdef'd test code; ws2_32 auto-links on MSVC.
if(HSM_COLLECTOR_HTTP)
    target_compile_definitions(hsm_collector_tests PRIVATE HSM_COLLECTOR_HTTP=1)
    # The conformance driver reads the registration bodies the recording server got (#1750).
    target_include_directories(hsm_collector_tests SYSTEM PRIVATE ${HSM_NLOHMANN_JSON_INCLUDES})
endif()

# The table block tests (#1848) compile only in the tables build. The test-only block reader
# (tests/table_block_test_reader.hpp) decompresses with libzstd, so the tests link it themselves.
if(HSM_COLLECTOR_TABLES)
    target_sources(hsm_collector_tests PRIVATE tests/hsm_table_block_tests.cpp)
    target_compile_definitions(hsm_collector_tests PRIVATE HSM_COLLECTOR_TABLES=1)
    target_link_libraries(hsm_collector_tests PRIVATE ${HSM_ZSTD_TARGET} ZLIB::ZLIB)
endif()

enable_testing()

# Large files (#1887): the file connection's answers, SHA-256, the platform layer, the state files, the
# uploader and the C ABI; the uploads against the scripted file side of tests/ws_test_server.hpp.
if(HSM_COLLECTOR_LARGE_FILES)
    foreach(name
            native_large_file_sha256_matches_the_standard_vectors
            native_large_file_modified_is_written_as_the_wire_asks
            native_large_file_every_answer_maps_to_its_kind
            native_large_file_hello_is_checked)
        add_test(NAME ${name} COMMAND hsm_collector_tests ${name})
    endforeach()
    # The uploads end to end: the C ABI, a collector on the session, the scripted file side.
    foreach(name
            native_large_file_mask_matches_both_collectors_rule
            native_large_file_handed_file_is_stored_and_deleted
            native_large_file_keep_mode_is_not_sent_again
            native_large_file_settle_rule_on_a_growing_file
            native_large_file_files_found_at_start_go_oldest_first
            native_large_file_speed_limit_waits_between_frames
            native_large_file_continues_after_a_drop
            native_large_file_continues_after_a_restart
            native_large_file_final_refusals_are_final_for_the_run
            native_large_file_no_room_is_tried_again
            native_large_file_three_discards_give_up
            native_large_file_close_1008_is_final
            native_large_file_empty_file_is_stored
            native_large_file_cpp_wrapper
            native_large_file_ordinary_send_above_the_threshold_is_routed
            native_large_file_route_missing_takes_todays_path
            native_large_file_secure_travels_in_begin
            native_large_file_unanswered_piece_is_sent_again
            native_large_file_corrupt_state_is_set_aside
            native_large_file_checksum_mismatch_sends_the_piece_again
            native_large_file_http_transport_is_unavailable
            native_large_file_argument_mistakes_and_dispose
            native_large_file_stop_and_dispose_in_the_middle
            native_large_file_missing_after_checking_begins_again
            native_large_file_begin_text_is_bounded
            native_large_file_routed_bad_comment_takes_todays_path
            native_large_file_piece_refusal_is_final
            native_large_file_not_held_is_bounded
            native_large_file_cancel_racing_stored
            native_large_file_refused_registration_takes_todays_path
            native_large_file_threshold_follows_the_session
            native_large_file_default_retry_is_thirty_seconds
            native_large_file_stop_gives_routed_sends_back
            native_large_file_close_1008_sends_routed_back
            native_large_file_routed_sends_are_bounded_in_bytes
            native_large_file_teardown_during_waits
            native_large_file_watch_release_racing_an_upload
            native_large_file_lifecycle_from_the_logger_is_refused
            native_large_file_discard_after_a_cut
            native_large_file_piece_send_timeout_begins_again
            native_large_file_end_unreadable_is_bounded
            native_large_file_routed_bound_full_takes_todays_path
            native_large_file_small_file_value_has_no_route_copy)
        add_test(NAME ${name} COMMAND hsm_collector_tests ${name})
    endforeach()
    if(WIN32)
        add_test(NAME native_large_file_writer_holds_the_file COMMAND hsm_collector_tests native_large_file_writer_holds_the_file)
    else()
        add_test(NAME native_large_file_changed_file_is_discarded_and_sent_again
            COMMAND hsm_collector_tests native_large_file_changed_file_is_discarded_and_sent_again)
        add_test(NAME native_large_file_bad_name_is_refused COMMAND hsm_collector_tests native_large_file_bad_name_is_refused)
    endif()
    foreach(name
            native_file_connection_open_sends_the_upgrade_hello_and_probe
            native_file_connection_whole_upload_is_stored
            native_file_connection_empty_file_is_stored
            native_file_connection_continues_after_a_cut
            native_file_connection_checksum_mismatch_sends_the_piece_again
            native_file_connection_repeat_piece_answers_the_servers_next
            native_file_connection_piece_ahead_answers_out_of_order
            native_file_connection_bad_zstd_frame_discards
            native_file_connection_end_check_failure_discards
            native_file_connection_end_checking_then_stored
            native_file_connection_discard_then_piece_is_not_held
            native_file_connection_discard_on_an_old_server_is_unknown_op
            native_file_connection_every_begin_status_reaches_its_kind
            native_file_connection_silent_answer_is_lost
            native_file_connection_cancel_ends_a_wait
            native_file_connection_a_new_connection_replaces_the_old
            native_file_connection_session_end_closes_it
            native_file_connection_unusable_hello_is_refused
            native_file_connection_protocol_errors_close_the_connection)
        add_test(NAME ${name} COMMAND hsm_collector_tests ${name})
    endforeach()
else()
    # A build without large files: every call exists and answers UNAVAILABLE.
    add_test(NAME native_large_file_build_without_them_is_unavailable COMMAND hsm_collector_tests native_large_file_build_without_them_is_unavailable)
endif()

if(HSM_COLLECTOR_TABLES)
    foreach(name
            native_table_crc_check_value
            native_table_schema_ids
            native_table_worked_example
            native_table_limits_and_rules_refused
            native_table_nulls
            native_table_nan_and_infinities_bit_exact
            native_table_seeded_round_trips
            native_table_thousand_tables
            native_table_block_over_frame_limit_is_refused
            native_table_writer_is_reusable
            native_table_test_reader_is_strict
            native_table_finish_refuses_impossible_reservations
            native_table_limit_arithmetic_cannot_overflow
            native_table_allocation_failure_leaves_the_writer_failed
            native_table_byte_swap_writes_little_endian
            native_table_buffers_grow_geometrically
            native_table_refused_finish_keeps_the_writer)
        add_test(NAME ${name} COMMAND hsm_collector_tests ${name})
    endforeach()
    # The managed golden blocks: the test reader must accept them, and the native writer must give
    # their header fields and decompressed payload for the same input.
    foreach(golden mixed nulls single-row)
        add_test(NAME native_table_golden_${golden}
            COMMAND hsm_collector_tests native_table_golden
                    ${CMAKE_CURRENT_SOURCE_DIR}/../../tests/HSMTableBlocks.Tests/Golden/format1/${golden}.htb
        )
    endforeach()
    # The pipeline with threads and the recording channel (#1848).
    foreach(name
            native_table_threads_only_while_running
            native_table_unavailable_decided_at_each_start
            native_table_writer_across_stop_and_start
            native_table_stop_drain_is_bounded
            native_table_losses_at_stop_reach_the_stop_line
            native_table_split_keeps_every_row
            native_table_too_large_is_final_and_sequences_never_go_back
            native_table_pack_failure_settles_every_row
            native_table_reports_reach_the_host_with_no_lock_held
            native_table_over_connection_limits
            native_table_final_pack_observes_the_stop_budget
            native_table_impossible_row_count_is_a_wrong_shape
            native_table_start_failure_rolls_back
            native_table_stop_failure_completes
            native_table_stress_writers_ticks_and_restarts)
        add_test(NAME ${name} COMMAND hsm_collector_tests ${name})
    endforeach()
    set_tests_properties(native_table_stress_writers_ticks_and_restarts PROPERTIES TIMEOUT 600)
    # The table connection of the collector session (#1848 part 4), against the scripted table side of
    # tests/ws_test_server.hpp: the tables build with the session transport only.
    if(HSM_COLLECTOR_HTTP)
        foreach(name
                native_table_block_after_hello_and_probe
                native_table_every_ack_status_maps_to_its_answer
                native_table_lost_ack_then_duplicate
                native_table_close_1013_sends_the_same_frame
                native_table_close_1000_sends_the_same_frame
                native_table_upgrade_404_asked_again_later
                native_table_upgrade_400_asked_again_later
                native_table_upgrade_404_asked_with_the_next_session
                native_table_upgrade_400_asked_with_the_next_session
                native_table_upgrade_406_uses_the_backoff
                native_table_upgrade_503_uses_the_backoff
                native_table_upgrade_409_waits_for_the_next_session
                native_table_block_in_flight_across_a_new_session
                native_table_splits_by_the_hello_limits
                native_table_block_packed_before_a_smaller_hello
                native_table_stop_with_a_block_in_flight
                native_table_server_protocol_errors
                native_table_heartbeat
                native_table_start_stop_start
                native_table_dispose_from_every_state
                native_table_no_connection_without_a_table_sensor
                native_table_link_carries_4_and_16_mib_frames
                native_table_stress_writers_reconnects_and_stop
                native_table_cancel_reaches_a_closing_connection
                native_table_reports_are_said_once_per_kind
                native_table_retry_after_as_managed
                native_table_service_reports_the_connection_of_a_new_session
                native_table_three_lost_connections_keep_the_block_at_the_head
                native_table_stuck_write_sends_the_same_frame_on_the_next_connection
                native_table_stop_during_a_stuck_write_counts_the_rows_once)
            add_test(NAME ${name} COMMAND hsm_collector_tests ${name})
        endforeach()
        # #1848 step 6: a write that does not end would hold the test; the timeout fails it.
        set_tests_properties(native_table_stuck_write_sends_the_same_frame_on_the_next_connection
                             native_table_stop_during_a_stuck_write_counts_the_rows_once PROPERTIES TIMEOUT 300)
        set_tests_properties(native_table_stress_writers_reconnects_and_stop native_table_dispose_from_every_state
                             native_table_every_ack_status_maps_to_its_answer PROPERTIES TIMEOUT 600)
    endif()
    # A report written under a lock the host's callback takes again deadlocks: the timeout fails it.
    set_tests_properties(native_table_reports_reach_the_host_with_no_lock_held PROPERTIES TIMEOUT 120)
    # Blocks and their rows as text, read by the managed reader in NativeBlockVectorTests
    # (HSM_NATIVE_TABLE_BLOCKS_DIR=<build>/table-block-vectors; the CI HTTP lane runs both).
    add_test(NAME native_table_write_vectors
        COMMAND hsm_collector_tests native_table_write_vectors ${CMAKE_CURRENT_BINARY_DIR}/table-block-vectors
    )
endif()

if(HSM_COLLECTOR_HTTP)
    add_test(NAME native_http_transport_posts_to_capture_server
        COMMAND hsm_collector_tests native_http_transport_posts_to_capture_server
    )
    # #1653: connection reuse across requests (handle pool), and its failure modes.
    add_test(NAME native_http_transport_reuses_connection
        COMMAND hsm_collector_tests native_http_transport_reuses_connection
    )
    add_test(NAME native_http_transport_retires_connection_after_its_lifetime
        COMMAND hsm_collector_tests native_http_transport_retires_connection_after_its_lifetime
    )
    add_test(NAME native_http_transport_concurrent_posts_then_reuse
        COMMAND hsm_collector_tests native_http_transport_concurrent_posts_then_reuse
    )
    add_test(NAME native_http_transport_cancelled_send_never_leaves
        COMMAND hsm_collector_tests native_http_transport_cancelled_send_never_leaves
    )
    add_test(NAME native_http_transport_recovers_after_timeout
        COMMAND hsm_collector_tests native_http_transport_recovers_after_timeout
    )
    add_test(NAME native_http_transport_survives_server_dropping_kept_connection
        COMMAND hsm_collector_tests native_http_transport_survives_server_dropping_kept_connection
    )
    # #2006: the address line of Start, with the HTTP transport and with the session. Needs no server
    # and no libcurl with WebSocket.
    add_test(NAME native_http_start_says_the_server_address
        COMMAND hsm_collector_tests native_http_start_says_the_server_address
    )
    add_test(NAME native_session_start_says_the_server_address
        COMMAND hsm_collector_tests native_session_start_says_the_server_address
    )
    # #2006: the line drops the userinfo of a server address.
    add_test(NAME native_http_start_line_carries_no_userinfo
        COMMAND hsm_collector_tests native_http_start_line_carries_no_userinfo
    )
    # #1662: native WebSocket client on libcurl's WebSocket API (collector session step 1,
    # ADR-0017). The connection tests need a libcurl >= 8.14.0 built with ws/wss; on any other
    # they skip and say so, unless HSM_REQUIRE_WEBSOCKET=1 makes that a failure (the CI HTTP lane).
    add_test(NAME native_ws_reports_libcurl_support
        COMMAND hsm_collector_tests native_ws_reports_libcurl_support
    )
    add_test(NAME native_ws_fixture_accept_key_matches_rfc
        COMMAND hsm_collector_tests native_ws_fixture_accept_key_matches_rfc
    )
    add_test(NAME native_ws_opens_with_headers_and_subprotocol
        COMMAND hsm_collector_tests native_ws_opens_with_headers_and_subprotocol
    )
    add_test(NAME native_ws_tolerates_interim_response_and_outlives_open_timeout
        COMMAND hsm_collector_tests native_ws_tolerates_interim_response_and_outlives_open_timeout
    )
    add_test(NAME native_ws_lingering_close_reaches_server
        COMMAND hsm_collector_tests native_ws_lingering_close_reaches_server
    )
    add_test(NAME native_ws_round_trips_text_messages
        COMMAND hsm_collector_tests native_ws_round_trips_text_messages
    )
    add_test(NAME native_ws_receives_server_push_while_idle
        COMMAND hsm_collector_tests native_ws_receives_server_push_while_idle
    )
    add_test(NAME native_ws_detects_server_close_and_drop
        COMMAND hsm_collector_tests native_ws_detects_server_close_and_drop
    )
    add_test(NAME native_ws_refused_upgrade_reports_status
        COMMAND hsm_collector_tests native_ws_refused_upgrade_reports_status
    )
    add_test(NAME native_ws_tells_a_close_frame_from_a_tcp_close
        COMMAND hsm_collector_tests native_ws_tells_a_close_frame_from_a_tcp_close
    )
    add_test(NAME native_ws_assembles_fragmented_messages
        COMMAND hsm_collector_tests native_ws_assembles_fragmented_messages
    )
    add_test(NAME native_ws_cancel_unblocks_receive
        COMMAND hsm_collector_tests native_ws_cancel_unblocks_receive
    )
    add_test(NAME native_ws_refuses_binary_and_oversized_messages
        COMMAND hsm_collector_tests native_ws_refuses_binary_and_oversized_messages
    )
    # #1848: binary frames (up to 16 MiB), the receive cap per connection, and a second WebSocket
    # to the session route beside the session (the table connection's lower half).
    add_test(NAME native_ws_sends_binary_frames_intact
        COMMAND hsm_collector_tests native_ws_sends_binary_frames_intact
    )
    # #1848 step 6: what bounds a send (the wait before every write into libcurl). A send that does
    # not end fails by the timeout, never by a measured duration.
    foreach(name
            native_ws_every_write_waits_for_the_socket
            native_ws_send_to_a_peer_that_stops_reading
            native_ws_close_writes_nothing_to_a_full_socket
            native_ws_send_stops_at_its_deadline)
        add_test(NAME ${name} COMMAND hsm_collector_tests ${name})
        set_tests_properties(${name} PROPERTIES TIMEOUT 300)
    endforeach()
    add_test(NAME native_ws_receive_cap_is_set_per_connection
        COMMAND hsm_collector_tests native_ws_receive_cap_is_set_per_connection
    )
    add_test(NAME native_ws_second_connection_opens_beside_the_session
        COMMAND hsm_collector_tests native_ws_second_connection_opens_beside_the_session
    )
    add_test(NAME native_ws_second_connection_refusal_reports_its_status
        COMMAND hsm_collector_tests native_ws_second_connection_refusal_reports_its_status
    )
    # #1668: the collector session as the transport. Like the native_ws_* tests above they need a
    # libcurl with WebSocket and skip, saying so, on one without.
    add_test(NAME native_session_delivers_registrations_and_values
        COMMAND hsm_collector_tests native_session_delivers_registrations_and_values
    )
    add_test(NAME native_session_queues_while_refused_and_delivers_after_connect
        COMMAND hsm_collector_tests native_session_queues_while_refused_and_delivers_after_connect
    )
    add_test(NAME native_session_reconnects_after_a_drop
        COMMAND hsm_collector_tests native_session_reconnects_after_a_drop
    )
    add_test(NAME native_session_logs_how_a_session_ended
        COMMAND hsm_collector_tests native_session_logs_how_a_session_ended
    )
    add_test(NAME native_session_logs_open_failures_by_kind
        COMMAND hsm_collector_tests native_session_logs_open_failures_by_kind
    )
    add_test(NAME native_session_ack_timeout_reopens_and_resends
        COMMAND hsm_collector_tests native_session_ack_timeout_reopens_and_resends
    )
    add_test(NAME native_session_splits_a_batch_to_the_frame_limit
        COMMAND hsm_collector_tests native_session_splits_a_batch_to_the_frame_limit
    )
    add_test(NAME native_session_partly_delivered_batch_is_not_sent_twice
        COMMAND hsm_collector_tests native_session_partly_delivered_batch_is_not_sent_twice
    )
    add_test(NAME native_session_splits_a_registration_batch_to_the_frame_limit
        COMMAND hsm_collector_tests native_session_splits_a_registration_batch_to_the_frame_limit
    )
    add_test(NAME native_session_split_registration_retries_only_the_failed_part
        COMMAND hsm_collector_tests native_session_split_registration_retries_only_the_failed_part
    )
    add_test(NAME native_session_delivers_file_values
        COMMAND hsm_collector_tests native_session_delivers_file_values
    )
    add_test(NAME native_session_hands_pushed_directives_to_the_host
        COMMAND hsm_collector_tests native_session_hands_pushed_directives_to_the_host
    )
    add_test(NAME native_session_oversized_value_is_dropped_once
        COMMAND hsm_collector_tests native_session_oversized_value_is_dropped_once
    )
    add_test(NAME native_session_value_at_the_frame_limit_does_not_stall_the_sender
        COMMAND hsm_collector_tests native_session_value_at_the_frame_limit_does_not_stall_the_sender
    )
    # A regression here is a sender that spins forever: fail in a minute, not at ctest's default.
    set_tests_properties(native_session_value_at_the_frame_limit_does_not_stall_the_sender PROPERTIES TIMEOUT 90)
    add_test(NAME native_session_transport_request_contract
        COMMAND hsm_collector_tests native_session_transport_request_contract
    )
    # #1848: the hello's sessionId, the session generation, and the shared reconnect backoff.
    add_test(NAME native_session_reports_session_id_and_generation
        COMMAND hsm_collector_tests native_session_reports_session_id_and_generation
    )
    add_test(NAME native_session_reconnect_backoff_keeps_its_formula
        COMMAND hsm_collector_tests native_session_reconnect_backoff_keeps_its_formula
    )
    add_test(NAME native_http_live_send_posts_to_capture_server
        COMMAND hsm_collector_tests native_http_live_send_posts_to_capture_server
    )
    add_test(NAME native_http_posts_file_values_in_the_wire_format
        COMMAND hsm_collector_tests native_http_posts_file_values_in_the_wire_format
    )
    add_test(NAME native_http_server_get_fetches_with_the_collectors_headers
        COMMAND hsm_collector_tests native_http_server_get_fetches_with_the_collectors_headers
    )
    add_test(NAME native_http_hands_header_directives_to_the_host
        COMMAND hsm_collector_tests native_http_hands_header_directives_to_the_host
    )
    add_test(NAME native_http_registers_sensors_on_start
        COMMAND hsm_collector_tests native_http_registers_sensors_on_start
    )
    add_test(NAME native_http_registration_failure_logs_status
        COMMAND hsm_collector_tests native_http_registration_failure_logs_status
    )
    # #1432: the stop drain delivers on the real transport, stays bounded, and survives a restart.
    add_test(NAME native_http_stop_drain_delivers_to_healthy_server
        COMMAND hsm_collector_tests native_http_stop_drain_delivers_to_healthy_server
    )
    add_test(NAME native_http_stop_is_bounded_against_hung_server
        COMMAND hsm_collector_tests native_http_stop_is_bounded_against_hung_server
    )
    add_test(NAME native_http_dispose_is_bounded_against_hung_server
        COMMAND hsm_collector_tests native_http_dispose_is_bounded_against_hung_server
    )
    add_test(NAME native_http_stop_start_stop_delivers
        COMMAND hsm_collector_tests native_http_stop_start_stop_delivers
    )
    add_test(NAME native_http_registers_sensors_created_while_running
        COMMAND hsm_collector_tests native_http_registers_sensors_created_while_running
    )
    add_test(NAME native_http_alert_after_runtime_registration_reregisters
        COMMAND hsm_collector_tests native_http_alert_after_runtime_registration_reregisters
    )
    add_test(NAME native_http_rejected_runtime_registration_is_not_retried
        COMMAND hsm_collector_tests native_http_rejected_runtime_registration_is_not_retried
    )
    # #1515: a 5xx on the Start registration batch is retried on the worker's cycle.
    add_test(NAME native_http_connect_registration_is_retried_after_5xx
        COMMAND hsm_collector_tests native_http_connect_registration_is_retried_after_5xx
    )
    add_test(NAME native_http_restart_registration_is_retried_after_5xx
        COMMAND hsm_collector_tests native_http_restart_registration_is_retried_after_5xx
    )
    # #1528: the recovery Info line counts only registrations that were actually retried.
    add_test(NAME native_http_recovery_log_credits_only_retried_registrations
        COMMAND hsm_collector_tests native_http_recovery_log_credits_only_retried_registrations
    )
    # A module's log folder (#2118 part 4): a request of its own after the registrations, on a thread of its
    # own; a 4xx is final, a 5xx or no answer is retried with growing pauses and holds nothing else.
    add_test(NAME native_http_log_folder_of_another_module
        COMMAND hsm_collector_tests native_http_log_folder_of_another_module)
    add_test(NAME native_http_log_folder_report_goes_alone_after_registrations
        COMMAND hsm_collector_tests native_http_log_folder_report_goes_alone_after_registrations
    )
    add_test(NAME native_http_log_folder_refusal_is_final_and_logged
        COMMAND hsm_collector_tests native_http_log_folder_refusal_is_final_and_logged
    )
    add_test(NAME native_http_unanswered_log_folder_holds_nothing
        COMMAND hsm_collector_tests native_http_unanswered_log_folder_holds_nothing
    )
    add_test(NAME native_http_log_folder_not_taken_in_the_stop_drain_waits_for_the_next_start
        COMMAND hsm_collector_tests native_http_log_folder_not_taken_in_the_stop_drain_waits_for_the_next_start
    )
    add_test(NAME native_http_log_folder_retry_delays_match_net
        COMMAND hsm_collector_tests native_http_log_folder_retry_delays_match_net
    )
    add_test(NAME native_http_log_folder_is_retried_after_5xx
        COMMAND hsm_collector_tests native_http_log_folder_is_retried_after_5xx
    )
    # The kinds a module declares (#2118 part 5b) ride in the folder's request, through a retry.
    add_test(NAME native_http_log_folder_kinds_travel_with_the_folder_and_survive_a_retry
        COMMAND hsm_collector_tests native_http_log_folder_kinds_travel_with_the_folder_and_survive_a_retry
    )
    add_test(NAME native_session_log_folder_report_is_a_commands_frame_of_its_own
        COMMAND hsm_collector_tests native_session_log_folder_report_is_a_commands_frame_of_its_own
    )
    # A report made while the collector starts: launched by Start, once the session exists and the registrations
    # were posted. The two session cases are for a ThreadSanitizer build with HTTP.
    add_test(NAME native_session_log_folder_report_from_the_starting_callback_arrives_once
        COMMAND hsm_collector_tests native_session_log_folder_report_from_the_starting_callback_arrives_once
    )
    add_test(NAME native_session_log_folder_reports_from_another_thread_while_starting_and_stopping
        COMMAND hsm_collector_tests native_session_log_folder_reports_from_another_thread_while_starting_and_stopping
    )
    add_test(NAME native_http_log_folder_report_from_the_starting_callback_goes_after_the_registrations
        COMMAND hsm_collector_tests native_http_log_folder_report_from_the_starting_callback_goes_after_the_registrations
    )
    add_test(NAME native_transports_say_whether_a_cancelled_request_left
        COMMAND hsm_collector_tests native_transports_say_whether_a_cancelled_request_left
    )
    add_test(NAME native_session_log_folder_report_right_before_a_stop_arrives_once
        COMMAND hsm_collector_tests native_session_log_folder_report_right_before_a_stop_arrives_once
    )
endif()

# Table sensors in every build (#1848): the C ABI, the wrapper and the pipeline's parts. Without
# HSM_COLLECTOR_TABLES every table sensor is Unavailable, and these say so.
foreach(name
        native_table_path_normalization
        native_table_time_conversion
        native_table_buffer_growth_and_swap
        native_table_buffer_failed_growth
        native_table_buffer_null_map_on_first_use
        native_table_bound_never_overshoots
        native_table_ledger_counts_by_reason
        native_table_backlog_keeps_block_in_flight
        native_table_abi_rejects_wrong_shapes
        native_table_create_racing_dispose_is_refused
        native_table_unavailable_says_why
        native_table_host_without_table_sensors
        native_table_handle_outlives_collector
        native_table_wrapper_matches_abi)
    add_test(NAME ${name} COMMAND hsm_collector_tests ${name})
endforeach()

add_test(NAME native_invalid_argument_clears_out_params
    COMMAND hsm_collector_tests native_invalid_argument_clears_out_params
)
add_test(NAME native_enum_sensor_with_sensor_options_validates_arguments
    COMMAND hsm_collector_tests native_enum_sensor_with_sensor_options_validates_arguments
)
add_test(NAME native_add_after_collector_destroy_is_rejected
    COMMAND hsm_collector_tests native_add_after_collector_destroy_is_rejected
)
add_test(NAME native_set_description_rebuilds_the_registration
    COMMAND hsm_collector_tests native_set_description_rebuilds_the_registration
)
add_test(NAME native_sent_json_failure_reports_fresh_error
    COMMAND hsm_collector_tests native_sent_json_failure_reports_fresh_error
)
# #1444: the last-error string is read on one thread while another rewrites it (TSan proves it).
add_test(NAME native_last_error_is_safe_under_concurrent_failures
    COMMAND hsm_collector_tests native_last_error_is_safe_under_concurrent_failures
)
add_test(NAME native_wrapper_sent_json_missing_throws_message
    COMMAND hsm_collector_tests native_wrapper_sent_json_missing_throws_message
)
add_test(NAME native_wrapper_registration_matches_abi
    COMMAND hsm_collector_tests native_wrapper_registration_matches_abi
)
add_test(NAME native_wrapper_alert_builder_matches_abi
    COMMAND hsm_collector_tests native_wrapper_alert_builder_matches_abi
)
add_test(NAME native_wrapper_value_path_posts_through
    COMMAND hsm_collector_tests native_wrapper_value_path_posts_through
)
add_test(NAME native_wrapper_lifetime_move_semantics
    COMMAND hsm_collector_tests native_wrapper_lifetime_move_semantics
)
add_test(NAME native_wrapper_callbacks_bridge_std_function
    COMMAND hsm_collector_tests native_wrapper_callbacks_bridge_std_function
)

set(NATIVE_REGRESSION_TESTS
    native_create_rejects_null_server_address
    native_create_rejects_blank_server_address
    native_create_rejects_null_access_key
    native_create_rejects_blank_access_key
    native_slash_only_module_is_omitted_from_payload_path
    native_slash_only_computer_name_is_omitted_from_payload_path
    native_slash_only_module_and_computer_name_are_omitted_from_payload_path
    native_whitespace_only_path_is_rejected
    native_instant_string_null_value_is_invalid_and_not_sent
    native_last_value_string_null_default_is_invalid
    native_last_value_string_null_update_is_invalid_and_preserves_previous
    native_json_escapes_control_chars_in_string_value
    native_json_escapes_control_chars_in_comment
    native_json_escapes_control_chars_in_path
    native_json_escapes_control_chars_in_options_path_prefix
    native_file_from_path_derives_name_extension_and_content
    native_file_from_path_missing_file_returns_not_found_and_sends_nothing
    native_file_from_path_before_start_is_rejected_without_reading
    native_double_nan_is_rejected_and_not_sent
    native_double_positive_infinity_is_rejected_and_not_sent
    native_double_negative_infinity_is_rejected_and_not_sent
    native_invalid_status_on_instant_value_is_rejected_and_not_sent
    native_invalid_status_on_last_value_preserves_previous_snapshot
    native_version_matches_macro
    native_status_tracks_lifecycle
    native_dispose_is_terminal_and_idempotent
    native_dispose_from_running_stops
    native_lifecycle_listener_receives_transitions
    native_lifecycle_listener_exception_is_isolated
    native_wire_iso_from_unix_ms_matches_net
    native_wire_value_json_matches_net_byte_layout
    native_wire_bar_json_matches_net_byte_layout
    native_double_format_handles_non_finite
    native_double_format_matches_net_core_layout
    native_wire_file_json_matches_net_byte_layout
    native_wire_timespan_and_version_match_net
    native_wire_registration_json_matches_net_byte_layout
    native_wire_log_folder_json_matches_net_byte_layout
    native_log_folder_reports_stay_bounded
    native_log_folder_report_text_is_the_calling_threads_own
    native_wire_registration_with_previous_paths_matches_net_byte_layout
    native_wire_registration_with_alerts_matches_net_byte_layout
    native_wire_registration_full_options_matches_net_byte_layout
    native_version_string_matches_net
    native_alert_scheduled_notification_matches_net
    native_default_sensor_wire_matches_net
    native_default_sensor_group_composition
    native_module_version_sensors_emit_start_value
    native_module_version_skips_product_when_missing
    native_collector_self_monitoring_emits
    # #1453: the group may be registered after Start — the handle publish must be synchronized
    # against the self-monitor thread (the TSan preset is what proves it).
    native_self_monitor_handle_published_after_start_is_synchronized
    # ... and a group registered after Start arms the loop, instead of registering an
    # empty heartbeat whose 1 min TTL then alerts on a healthy collector.
    native_self_monitoring_added_after_start_arms_the_heartbeat
    # ... arming must not take the lifecycle lock (a listener holding it may register a
    # group), and a handle published mid-sleep must wake the loop instead of waiting it out.
    native_self_monitoring_group_from_listener_does_not_deadlock
    native_late_heartbeat_handle_wakes_the_sleeping_loop
    # #1437: the heartbeat follows the sensor's post period, not the package-collect period.
    native_service_alive_beats_on_its_own_period
    # #1459: a dispatched package must read as a non-zero size (KB, not MB).
    native_package_content_size_reports_kilobytes
    # #1480: Package process time is the average queue wait (managed AvrTimeInQueue), a retry keeps
    # the first enqueue stamp, and the four queue-stat rows carry the managed descriptions.
    native_package_process_time_is_the_average_queue_wait
    native_package_process_time_keeps_the_first_enqueue_across_a_retry
    # ... and a retry dropped at capacity is counted in Queue overflow (managed #1088), with Stop
    # folding the last partial cycle's drops instead of losing them.
    native_requeue_drop_at_capacity_counts_as_overflow
    # ... and a drop after Stop's final fold is logged, never carried into the next run.
    native_late_stop_drop_is_logged_and_not_inherited_by_the_next_run
    # #1508: without the Queue overflow sensor the Stop line names the run's drops, at Error.
    native_stop_overflow_log_without_the_queue_sensor_names_the_run
    native_queue_stat_descriptions_match_managed
    # #1433: .module start/stop markers mirror managed (first heartbeat false, version Start:/Stop:).
    native_service_alive_marks_the_first_beat
    native_version_sensor_marks_start_and_stop
    native_version_marker_is_emitted_once_per_run
    native_version_marker_added_while_running_marks_that_run
    native_metric_source_seam_lifecycle
    native_metric_source_drives_default_bar_sensor
    native_metric_source_drives_custom_double_sensor
    # #1426: a read failure is reported instead of skipped, and a typed source carries a TimeSpan +
    # status + comment on its own refresh cadence. The prediction math is unit-tested on its own.
    native_metric_sample_error_is_reported
    native_metric_timespan_source_posts_typed_value
    native_disk_prediction_calibrates_then_predicts
    native_disk_prediction_decays_when_drain_stops
    native_disk_prediction_reports_growth_when_space_is_freed
    native_disk_prediction_relaxes_when_free_space_flaps
    native_disk_prediction_reports_no_drain_on_idle_disk
    native_disk_prediction_clamps_absurdly_slow_drain
    native_disk_prediction_calibration_counts_measurements
    native_disk_prediction_matches_the_reported_host
    native_disk_prediction_barely_moves_on_a_ten_minute_burst
    # #1428: metric-driven default bars post partials of a 5-min bar (manual clock, managed-derived values).
    native_metric_bar_partial_posts_keep_open_time
    native_metric_bar_rolls_over_at_window_boundary
    native_metric_bar_flushes_partial_on_stop
    native_built_in_push_bar_posts_partials
    native_built_in_push_bar_publishes_are_ordered
    # native_windows_metric_sources_produce_live_value is registered below (Windows only).
    native_prototype_merge_pins_identity_overrides_metadata
    native_http_endpoint_routing_matches_net
    native_http_retry_policy_matches_net
    native_lifecycle_listener_can_register_another_listener
    native_test_connection_reports_reachable
    native_max_sensors_cap_rejects_beyond_limit
    native_create_rejects_negative_option_fields
    native_logger_sink_can_be_set_and_cleared
    native_scheduler_clock_seam_drives_periodic_posts
    native_scheduler_on_error_isolates_throwing_callback
    native_logger_deduplicates_repeated_errors_within_window
    native_logger_zero_window_logs_every_error
    native_logging_emits_lifecycle_events
    native_start_says_no_address_without_a_transport
    native_address_without_userinfo
    native_file_logger_writes_to_dated_file
    native_retry_meeting_full_queue_is_dropped_not_evicting_queued_values
    native_retry_below_capacity_is_always_redelivered
    cpu_select_top_n_selects_busiest_above_threshold
    tcp_failure_accumulator_seeds_baseline_first_tick
    tcp_failure_accumulator_returns_delta_after_seed
    tcp_failure_accumulator_sums_both_families
    tcp_failure_accumulator_quiet_interval_returns_nullopt
    tcp_failure_accumulator_counter_reset_contributes_zero
    tcp_failure_accumulator_reset_in_one_family_keeps_other_delta
    tcp_failure_accumulator_unreadable_family_keeps_baseline
    tcp_failure_accumulator_neither_readable_returns_nullopt
    tcp_failure_accumulator_families_seed_independently
    # #1752: the sampler seam (family readers in, error report out). Portable, so the report of
    # "neither address family could be read" is pinned on every lane, not only where the OS read runs.
    tcp_failure_sampler_reports_when_neither_family_is_readable
    tcp_failure_sampler_stays_quiet_when_one_family_is_readable
    tcp_failure_sampler_report_collapses_in_the_collector_error_channel
    # Linux /proc parser + delta math (#1414). Portable: pure functions over sample text, run on
    # every lane; the fixture values are shared with the managed ProcParsersTests.
    proc_stat_parses_aggregate_cpu_line
    proc_stat_excludes_guest_fields_from_total
    proc_stat_rejects_non_aggregate_and_malformed_input
    proc_stat_cpu_usage_computes_busy_percent_from_delta
    proc_stat_cpu_usage_clamps_and_skips_degenerate_samples
    proc_meminfo_prefers_mem_available
    proc_meminfo_falls_back_when_mem_available_missing
    proc_self_stat_parses_cpu_ticks_and_rss
    process_cpu_usage_mirrors_managed_percent_math
)

foreach(name IN LISTS NATIVE_REGRESSION_TESTS)
    add_test(NAME ${name}
        COMMAND hsm_collector_tests ${name}
    )
endforeach()

# Windows-only smoke: the real PDH metric-source factory drives a live Total CPU reading (#1164), plus a
# Process sensor binding to the PID-resolved current-process instance.
if(WIN32)
    add_test(NAME native_windows_metric_sources_produce_live_value
        COMMAND hsm_collector_tests native_windows_metric_sources_produce_live_value
    )
    add_test(NAME native_windows_process_metric_resolves_current_process
        COMMAND hsm_collector_tests native_windows_process_metric_resolves_current_process
    )
    # #1426: the disk readers bind by drive letter, so only a row naming one as a standalone token
    # may bind — the letter-less Unix rows must not land on drive N:. #1421 added the same test
    # independently; this is the reconciled copy, which asserts the binding DECISION rather than a
    # sample/recreate count (neither count can discriminate once a failed disk read answers
    # SAMPLE_ERROR and so keeps its source).
    add_test(NAME native_windows_disk_binds_only_lettered_rows
        COMMAND hsm_collector_tests native_windows_disk_binds_only_lettered_rows
    )
    # #1189 follow-up: host sensors must actually emit, not register empty.
    add_test(NAME native_windows_info_sensors_emit_values
        COMMAND hsm_collector_tests native_windows_info_sensors_emit_values
    )
    # Wrapper-parity gap #2: the live service-status sampler posts a named service's status.
    add_test(NAME native_service_status_sensor_emits_running_for_critical_service
        COMMAND hsm_collector_tests native_service_status_sensor_emits_running_for_critical_service
    )
    add_test(NAME native_service_status_sensor_reports_missing_service
        COMMAND hsm_collector_tests native_service_status_sensor_reports_missing_service
    )
    # The opt-in TCP connection failure rate sensor registers a Rate sensor at Start (Windows-only, as
    # EnableTcpConnectionFailureRateSensor is a no-op elsewhere).
    add_test(NAME native_tcp_failure_rate_sensor_registers
        COMMAND hsm_collector_tests native_tcp_failure_rate_sensor_registers
    )
    # #1752: a repeated enable call keeps the first period and reports another one (Windows-only for
    # the same reason: off Windows the call is refused before it looks at the period).
    add_test(NAME native_tcp_failure_rate_repeated_enable_keeps_the_first_period
        COMMAND hsm_collector_tests native_tcp_failure_rate_repeated_enable_keeps_the_first_period
    )
    # #1414: the Linux factory must refuse to install off Linux instead of silently doing nothing.
    add_test(NAME native_linux_metric_sources_rejected_off_linux
        COMMAND hsm_collector_tests native_linux_metric_sources_rejected_off_linux
    )
endif()

# Linux-only smoke (#1414): the real /proc + statvfs factory must drive live values for the Unix
# default set, guarding against the registered-but-empty sensor class #1189 exposed on Windows.
if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
    add_test(NAME native_linux_metric_sources_produce_live_value
        COMMAND hsm_collector_tests native_linux_metric_sources_produce_live_value
    )
    add_test(NAME native_linux_process_metrics_produce_live_value
        COMMAND hsm_collector_tests native_linux_process_metrics_produce_live_value
    )
    add_test(NAME native_linux_free_disk_binds_only_the_unix_row
        COMMAND hsm_collector_tests native_linux_free_disk_binds_only_the_unix_row
    )
    add_test(NAME native_linux_disk_prediction_produces_live_value
        COMMAND hsm_collector_tests native_linux_disk_prediction_produces_live_value
    )
endif()

function(add_conformance_test name fixture)
    add_test(
        NAME ${name}
        COMMAND hsm_collector_tests ${name}
                ${CMAKE_CURRENT_SOURCE_DIR}/../../../tests/conformance/collector/${fixture}
    )
endfunction()

add_conformance_test(conformance_instant_int_contract instant_int_contract.hsmtest)
add_conformance_test(conformance_lifecycle_int_contract lifecycle_int_contract.hsmtest)
add_conformance_test(conformance_stress_int_contract stress_int_contract.hsmtest)
add_conformance_test(conformance_stress_mixed_contract stress_mixed_contract.hsmtest)
add_conformance_test(conformance_value_int_contract value_int_contract.hsmtest)
add_conformance_test(conformance_cardinality_int_contract cardinality_int_contract.hsmtest)
add_conformance_test(conformance_instant_mixed_contract instant_mixed_contract.hsmtest)
add_conformance_test(conformance_last_value_contract last_value_contract.hsmtest)
add_conformance_test(conformance_enum_contract enum_contract.hsmtest)
add_conformance_test(conformance_bar_int_contract bar_int_contract.hsmtest)
add_conformance_test(conformance_bar_double_contract bar_double_contract.hsmtest)
add_conformance_test(conformance_bar_partial_contract bar_partial_contract.hsmtest)
add_conformance_test(conformance_bar_rollover_contract bar_rollover_contract.hsmtest)
add_conformance_test(conformance_bar_sampled_partial_contract bar_sampled_partial_contract.hsmtest)
add_conformance_test(conformance_bar_options_contract bar_options_contract.hsmtest)
# Native-only (owner decision 2026-10-07, #1529): the managed driver never discovers collector/native/.
add_conformance_test(conformance_bar_stddev_contract native/bar_stddev_contract.hsmtest)
add_conformance_test(conformance_queue_overflow_contract queue_overflow_contract.hsmtest)
add_conformance_test(conformance_sender_retry_contract sender_retry_contract.hsmtest)
add_conformance_test(conformance_flush_contract flush_contract.hsmtest)
add_conformance_test(conformance_stop_drain_contract stop_drain_contract.hsmtest)
add_conformance_test(conformance_rate_contract rate_contract.hsmtest)
add_conformance_test(conformance_function_contract function_contract.hsmtest)
add_conformance_test(conformance_file_contract file_contract.hsmtest)
add_conformance_test(conformance_number_format_contract number_format_contract.hsmtest)
add_conformance_test(conformance_registration_contract registration_contract.hsmtest)
add_conformance_test(conformance_timespan_version_contract timespan_version_contract.hsmtest)
add_conformance_test(conformance_alert_registration_contract alert_registration_contract.hsmtest)
add_conformance_test(conformance_options_surface_contract options_surface_contract.hsmtest)
add_conformance_test(conformance_previous_paths_contract previous_paths_contract.hsmtest)
add_conformance_test(conformance_service_commands_contract service_commands_contract.hsmtest)
add_conformance_test(conformance_default_sensors_contract default_sensors_contract.hsmtest)
add_conformance_test(conformance_top_cpu_contract top_cpu_contract.hsmtest)
add_conformance_test(conformance_network_speed_contract network_speed_contract.hsmtest)
add_conformance_test(conformance_unix_default_sensors_contract unix_default_sensors_contract.hsmtest)
add_conformance_test(conformance_module_markers_contract module_markers_contract.hsmtest)
add_conformance_test(conformance_metric_source_contract metric_source_contract.hsmtest)
add_conformance_test(conformance_default_endpoint_contract default_endpoint_contract.hsmtest)
add_conformance_test(conformance_log_folder_contract log_folder_contract.hsmtest)

# The collector session scenarios (#1660 step 3) need the session transport, which exists in the
# HTTP build only. Their must-fail fixtures go with them.
if(HSM_COLLECTOR_HTTP)
    add_conformance_test(conformance_session_transport_contract session_transport_contract.hsmtest)
    foreach(session_meta
            meta_session_ints_once_missing
            meta_session_ints_once_duplicate
            meta_session_accepted_contains_wrong_text
            meta_session_frames_fit_too_small
            meta_session_no_request_contains_present
            meta_session_http_request_seen
            meta_session_directives_received_wrong_count
            meta_session_directive_received_wrong_text)
        add_test(
            NAME ${session_meta}
            COMMAND hsm_collector_tests meta_session_must_fail
                    ${CMAKE_CURRENT_SOURCE_DIR}/../../../tests/conformance/collector/meta/${session_meta}.hsmtest
        )
    endforeach()
endif()

# The stop drain scenarios about registrations (#1751) need a sender that is sent the
# registrations. For the native collector that is the HTTP transport (its in-memory sender is
# never sent one), so they exist in the HTTP build only, with the must-fail fixture of their
# assertion. stop_drain_contract above runs in every build.
if(HSM_COLLECTOR_HTTP)
    add_conformance_test(conformance_stop_drain_registration_contract stop_drain_registration_contract.hsmtest)
    add_test(
        NAME meta_sends_wrong_order
        COMMAND hsm_collector_tests meta_must_fail
                ${CMAKE_CURRENT_SOURCE_DIR}/../../../tests/conformance/collector/meta/meta_sends_wrong_order.hsmtest
    )
    # The order of a sensor's registrations across failed sends (#1750): same sender, same build.
    add_conformance_test(conformance_registration_order_contract registration_order_contract.hsmtest)
    add_test(
        NAME meta_last_delivered_registration_wrong_description
        COMMAND hsm_collector_tests meta_must_fail
                ${CMAKE_CURRENT_SOURCE_DIR}/../../../tests/conformance/collector/meta/meta_last_delivered_registration_wrong_description.hsmtest
    )
endif()

# Table sensors (#1846, #1848): the shared fixture and its must-fail meta fixture need the block writer
# and the test block reader, so the tables build only.
if(HSM_COLLECTOR_TABLES)
    add_conformance_test(conformance_table_sensor_contract table_sensor_contract.hsmtest)
    add_test(
        NAME meta_table_rows_wrong_count
        COMMAND hsm_collector_tests meta_must_fail
                ${CMAKE_CURRENT_SOURCE_DIR}/../../../tests/conformance/collector/meta/meta_table_rows_wrong_count.hsmtest
    )
    # The table connection of the collector session (#1848 part 4): the scripted session server takes it,
    # so it needs the session transport too.
    if(HSM_COLLECTOR_HTTP)
        add_conformance_test(conformance_table_connection_contract table_connection_contract.hsmtest)
    endif()
endif()

# Large file values (#1887): the uploader against the file connection of the scripted session server. Built with
# both HSM_COLLECTOR_HTTP and HSM_COLLECTOR_TABLES (HSM_COLLECTOR_LARGE_FILES).
if(HSM_COLLECTOR_LARGE_FILES)
    add_conformance_test(conformance_large_file_contract large_file_contract.hsmtest)
endif()

# collector/windows/: scenarios for sensors that exist only on Windows. The managed driver reads
# the folder on Windows only, too.
if(WIN32)
    add_conformance_test(conformance_tcp_failure_rate_contract windows/tcp_failure_rate_contract.hsmtest)
endif()

add_test(
    NAME native_default_sensors_wire_golden
    COMMAND hsm_collector_tests native_default_sensors_wire_golden
            ${CMAKE_CURRENT_SOURCE_DIR}/../../../tests/conformance/collector/golden/default_sensors_wire.golden
)

# Meta-suite ("test the tests"): must-FAIL fixtures with deliberately wrong
# expectations; the meta_must_fail runner passes only when the driver detects
# the failure. See tests/conformance/collector/meta/README.md.
function(add_meta_conformance_test fixture)
    get_filename_component(name ${fixture} NAME_WE)
    add_test(
        NAME ${name}
        COMMAND hsm_collector_tests meta_must_fail
                ${CMAKE_CURRENT_SOURCE_DIR}/../../../tests/conformance/collector/meta/${fixture}
    )
endfunction()

add_meta_conformance_test(meta_bar_field_wrong_mean.hsmtest)
add_meta_conformance_test(meta_bar_posts_sharing_open_time_unreachable.hsmtest)
add_meta_conformance_test(meta_each_value_once_missing.hsmtest)
add_meta_conformance_test(meta_eventually_value_above_unreachable.hsmtest)
add_meta_conformance_test(meta_no_new_payloads_but_arriving.hsmtest)
add_meta_conformance_test(meta_payload_contains_wrong_value.hsmtest)
add_meta_conformance_test(meta_payload_not_contains_present.hsmtest)
add_meta_conformance_test(meta_send_attempts_wrong_count.hsmtest)
add_meta_conformance_test(meta_sent_count_overcount.hsmtest)
add_meta_conformance_test(meta_sent_count_zero_but_sent.hsmtest)
add_meta_conformance_test(meta_unknown_action_rejected.hsmtest)
add_meta_conformance_test(meta_value_sequence_wrong_start.hsmtest)

# The driver of the table sensors' run against a real server (#1848 step 6). Built in the build with
# the session transport and table sensors, so the warnings gates compile it; not a ctest (it needs a
# server): NativeTableSensorEndToEndTests in the managed integration suite runs it.
if(HSM_COLLECTOR_HTTP AND HSM_COLLECTOR_TABLES)
    add_executable(hsm_table_e2e tests/server_e2e/hsm_table_e2e.cpp)
    target_link_libraries(hsm_table_e2e PRIVATE hsm_collector_cpp)
    target_compile_features(hsm_table_e2e PRIVATE cxx_std_17)
    hsm_collector_set_warnings(hsm_table_e2e)
    hsm_collector_apply_sanitizer(hsm_table_e2e)
endif()

endif() # HSM_COLLECTOR_BUILD_TESTS
