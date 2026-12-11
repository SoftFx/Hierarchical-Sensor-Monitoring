using HSMDataCollector.Core;
using HSMDataCollector.DefaultSensors;
using HSMDataCollector.Options;
using HSMDataCollector.Prototypes;
using HSMDataCollector.Prototypes.Collections;
using HSMDataCollector.Prototypes.Collections.Disks;
using HSMDataCollector.Prototypes.Collections.Network;
using HSMDataCollector.DefaultSensors.SystemInfo;
using HSMDataCollector.PublicInterface;
using HSMDataCollector.SyncQueue.Data;
using HSMDataCollector.Tests.Transport;
using HSMSensorDataObjects;
using HSMSensorDataObjects.SensorRequests;
using HSMSensorDataObjects.SensorValueRequests;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using HSMDataCollector.Alerts;
using HSMDataCollector.Extensions;

namespace HSMDataCollector.Tests
{
    public sealed partial class CollectorConformanceTests
    {
        [Theory]
        [MemberData(nameof(CollectorContractCases))]
        public async Task Collector_contract_matches_shared_fixture(string caseName, IReadOnlyList<ContractStep> steps)
        {
            Assert.False(string.IsNullOrWhiteSpace(caseName));

            var state = new ContractState();

            try
            {
                foreach (var step in steps)
                    await ExecuteStepAsync(state, step).ConfigureAwait(false);
            }
            finally
            {
                if (state.Collector != null)
                    await state.Collector.Stop().ConfigureAwait(false);

                state.Collector?.Dispose();
                state.SessionServer?.Dispose();
                CleanUpLargeFiles(state);
            }
        }

        public static IEnumerable<object[]> CollectorContractCases()
        {
            foreach (var contractFile in FindContractFiles())
            {
                var contractName = Path.GetFileNameWithoutExtension(contractFile);

                foreach (var testCase in ReadContractCases(contractFile))
                    yield return new object[] { contractName + ":" + testCase.Key, testCase.Value };
            }
        }

        // Meta-suite ("test the tests", #1094): every fixture under meta/ carries a deliberately
        // wrong expectation, and a correct driver MUST fail it. A driver that passes one is not
        // evaluating the assertion it claims to evaluate. A crash is not detection — the case
        // must surface as a thrown assertion/contract failure.
        [Theory]
        [MemberData(nameof(CollectorMetaMustFailCases))]
        public async Task Meta_must_fail_fixture_is_rejected_by_the_driver(string caseName, IReadOnlyList<ContractStep> steps)
        {
            Assert.False(string.IsNullOrWhiteSpace(caseName));

            var state = new ContractState();
            Exception detected = null;

            try
            {
                foreach (var step in steps)
                    await ExecuteStepAsync(state, step).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                detected = ex;
            }
            finally
            {
                if (state.Collector != null)
                    await state.Collector.Stop().ConfigureAwait(false);

                state.Collector?.Dispose();
                state.SessionServer?.Dispose();
                CleanUpLargeFiles(state);
            }

            Assert.True(detected != null, $"Must-fail fixture '{caseName}' passed — the driver is not detecting wrong expectations.");
        }

        // Differential-fuzzer entry point: executes generator-produced fixtures from the
        // directory named by HSM_CONFORMANCE_FUZZ_DIR (scripts/fuzz-conformance.ps1). When the
        // variable is unset (normal CI/dev runs), a single empty sentinel case keeps xUnit happy.
        [Theory]
        [MemberData(nameof(CollectorFuzzCases))]
        public Task Fuzz_fixture_executes(string caseName, IReadOnlyList<ContractStep> steps) =>
            Collector_contract_matches_shared_fixture(caseName, steps);

        public static IEnumerable<object[]> CollectorFuzzCases()
        {
            var directory = Environment.GetEnvironmentVariable("HSM_CONFORMANCE_FUZZ_DIR");

            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            {
                yield return new object[] { "fuzz-disabled", (IReadOnlyList<ContractStep>)new List<ContractStep>() };
                yield break;
            }

            foreach (var contractFile in Directory.GetFiles(directory, "*.hsmtest").OrderBy(x => x, StringComparer.Ordinal))
            {
                var contractName = Path.GetFileNameWithoutExtension(contractFile);

                foreach (var testCase in ReadContractCases(contractFile))
                    yield return new object[] { contractName + ":" + testCase.Key, testCase.Value };
            }
        }

        public static IEnumerable<object[]> CollectorMetaMustFailCases()
        {
            foreach (var contractFile in FindMetaContractFiles())
            {
                var contractName = Path.GetFileNameWithoutExtension(contractFile);
                var cases = ReadContractCases(contractFile);

                // Drivers abort a fixture on the first failing step, so a second case in a
                // must-fail fixture would never be proven — one mutation per file.
                if (cases.Count != 1)
                    throw new InvalidOperationException($"Meta fixture '{contractName}' must contain exactly one case.");

                foreach (var testCase in cases)
                    yield return new object[] { contractName + ":" + testCase.Key, testCase.Value };
            }
        }

        private static async Task ExecuteStepAsync(ContractState state, ContractStep step)
        {
            switch (step.Action)
            {
                case "create_collector":
                    state.Sender = new RecordingSender();
                    state.Collector = CreateCollector(state.Sender);
                    break;

                case "create_collector_with_identity":
                    state.Sender = new RecordingSender();
                    state.Collector = CreateCollector(
                        state.Sender,
                        computerName: ExpandTextToken(step.Arg(0)),
                        module: ExpandTextToken(step.Arg(1)));
                    break;

                case "expect_create_collector_rejected":
                    ExpectCollectorCreateRejected(
                        accessKey: ExpandTextToken(step.Arg(0)),
                        serverAddress: ExpandTextToken(step.Arg(1)),
                        port: step.TryArg(2, out var port) ? int.Parse(port) : CollectorOptions.DefaultPort);
                    break;

                case "expect_default_connection_address":
                    ExpectDefaultConnectionAddress(ExpandTextToken(step.Arg(0)));
                    break;

                case "start":
                    await state.Collector.Start().ConfigureAwait(false);
                    break;

                case "stop":
                    await state.Collector.Stop().ConfigureAwait(false);
                    break;

                case "create_int_sensor":
                    AddSensor(state, state.IntSensors, state.Collector.CreateIntSensor(ExpandTextToken(step.Arg(0))));
                    break;

                case "create_bool_sensor":
                    AddSensor(state, state.BoolSensors, state.Collector.CreateBoolSensor(ExpandTextToken(step.Arg(0))));
                    break;

                case "create_double_sensor":
                    AddSensor(state, state.DoubleSensors, state.Collector.CreateDoubleSensor(ExpandTextToken(step.Arg(0))));
                    break;

                case "create_string_sensor":
                    AddSensor(state, state.StringSensors, state.Collector.CreateStringSensor(ExpandTextToken(step.Arg(0))));
                    break;

                case "create_enum_sensor":
                    AddSensor(state, state.EnumSensors, state.Collector.CreateEnumSensor(ExpandTextToken(step.Arg(0))));
                    break;

                case "create_int_sensor_with_options":
                    AddSensor(state, state.IntSensors, state.Collector.CreateIntSensor(
                        ExpandTextToken(step.Arg(0)),
                        new InstantSensorOptions
                        {
                            TTL = long.Parse(step.Arg(1)) > 0 ? TimeSpan.FromMilliseconds(long.Parse(step.Arg(1))) : (TimeSpan?)null,
                            SensorUnit = int.Parse(step.Arg(2)) >= 0 ? (Unit)int.Parse(step.Arg(2)) : (Unit?)null,
                            Description = ExpandTextToken(step.Arg(3)),
                        }));
                    break;

                case "create_int_sensor_with_previous_paths":
                    // #1724: the managed surface is the options property; native sets them on the handle.
                    AddSensor(state, state.IntSensors, state.Collector.CreateIntSensor(
                        ExpandTextToken(step.Arg(0)),
                        new InstantSensorOptions
                        {
                            PreviousPaths = step.Arg(1).Split(';').Select(ExpandTextToken).ToList(),
                        }));
                    break;

                case "create_enum_sensor_with_options":
                    AddSensor(state, state.EnumSensors, state.Collector.CreateEnumSensor(
                        ExpandTextToken(step.Arg(0)),
                        new EnumSensorOptions
                        {
                            Description = ExpandTextToken(step.Arg(1)),
                            EnumOptions = ParseEnumOptions(step.Arg(2)),
                        }));
                    break;

                case "create_enum_sensor_full_options":
                    // Enum options AND the SensorOptions surface in one registration (the
                    // ServiceStatusPrototype shape); consumes any staged alerts like
                    // create_int_sensor_with_alerts does.
                    AddSensor(state, state.EnumSensors, state.Collector.CreateEnumSensor(
                        ExpandTextToken(step.Arg(0)),
                        BuildEnumFullOptions(state, step)));
                    break;

                case "create_int_sensor_full_options":
                    AddSensor(state, state.IntSensors, state.Collector.CreateIntSensor(
                        ExpandTextToken(step.Arg(0)),
                        new InstantSensorOptions
                        {
                            TTL = long.Parse(step.Arg(1)) > 0 ? TimeSpan.FromMilliseconds(long.Parse(step.Arg(1))) : (TimeSpan?)null,
                            SensorUnit = int.Parse(step.Arg(2)) >= 0 ? (Unit)int.Parse(step.Arg(2)) : (Unit?)null,
                            KeepHistory = long.Parse(step.Arg(3)) > 0 ? TimeSpan.FromMilliseconds(long.Parse(step.Arg(3))) : (TimeSpan?)null,
                            SelfDestroy = long.Parse(step.Arg(4)) > 0 ? TimeSpan.FromMilliseconds(long.Parse(step.Arg(4))) : (TimeSpan?)null,
                            Statistics = int.Parse(step.Arg(5)) >= 0 ? (StatisticsOptions)int.Parse(step.Arg(5)) : StatisticsOptions.None,
                            IsSingletonSensor = ParseTriBool(step.Arg(6)),
                            AggregateData = ParseTriBool(step.Arg(7)),
                            EnableForGrafana = ParseTriBool(step.Arg(8)),
                            IsComputerSensor = bool.Parse(step.Arg(9)),
                            SensorLocation = (SensorLocation)int.Parse(step.Arg(10)),
                            Description = ExpandTextToken(step.Arg(11)),
                            // Optional trailing DefaultAlertsOptions bitmask (absent => None).
                            DefaultAlertsOptions = step.TryArg(12, out var intDao) ? (DefaultAlertsOptions)long.Parse(intDao) : DefaultAlertsOptions.None,
                        }));
                    break;

                case "create_service_commands_sensor":
                    AddSensor(state, state.ServiceCommandsSensors, state.Collector.CreateServiceCommandsSensor());
                    break;

                case "add_default_sensor":
                    // Build the REAL default-sensor prototype's registration request (#1099) and record
                    // it. The native driver registers the same id via hsm_collector_add_default_sensor;
                    // both satisfy the fixture's expect_registration_contains substrings.
                    // arg(0)=id, arg(1)=disk_letter, arg(2)=interface_name — thread the interface
                    // through so a non-"Ethernet" fixture (or the fuzzer) registers the same path the
                    // native driver does, instead of always hardcoding "Ethernet".
                    // The collector's own options feed the queue-stat descriptions (#1480), as they do in
                    // production (PrototypesCollection.ApplyOptions) and in the native catalog.
                    state.Sender.RecordRegistration(BuildDefaultSensorRequest(
                        step.Arg(0),
                        OptionsOf(state.Collector),
                        step.TryArg(2, out var ifaceArg) ? ifaceArg : null));
                    break;

                case "add_collector_monitoring_sensors":
                    // The real ".module" collector-monitoring group — Service alive + Collector
                    // version + Collector errors — exactly what the native
                    // hsm_collector_add_collector_monitoring_sensors registers. The three sensors
                    // are OS-independent and both collections route to the same
                    // AddFullCollectorMonitoringCommon, but each collection refuses to register on
                    // the other platform, so the driver picks the host's collection the way a real
                    // application does.
                    if (DataCollector.IsWindowsOS)
                        state.Collector.Windows.AddCollectorMonitoringSensors();
                    else
                        state.Collector.Unix.AddCollectorMonitoringSensors();
                    break;

                case "add_queue_diagnostic_sensors":
                {
                    // The ".module/Collector queue stats" group, as hsm_collector_add_all_queue_diagnostic_sensors.
                    //
                    // Their bars are posted on wall-clock boundaries (every 15 s, and when a 5-minute bar
                    // closes) into the data queue the case's own values use: a case that ran across such a
                    // boundary had diagnostic values in its parked package or evicting its queued values
                    // from a queue of 10, and failed about once in 200 runs (requeue_drop_at_capacity:
                    // "expected 2, got 4", "expected 10 sent, got 8"). With a post period and a bar period
                    // whose first boundary is thousands of years away, nothing of theirs enters a queue
                    // during a case; they post what they hold when the collector stops, which is what the
                    // case reads (expect_bar_sum).
                    var quiet = new BarSensorOptions { PostDataPeriod = DiagnosticsNeverPost, BarPeriod = DiagnosticsNeverPost };

                    if (DataCollector.IsWindowsOS)
                        state.Collector.Windows.AddAllQueueDiagnosticSensors(quiet);
                    else
                        state.Collector.Unix.AddAllQueueDiagnosticSensors(quiet);
                    break;
                }

                case "service_send_custom":
                    state.ServiceCommandsSensors[int.Parse(step.Arg(0))].SendCustomCommand(ExpandTextToken(step.Arg(1)), ExpandTextToken(step.Arg(2)));
                    break;

                case "service_send_restart":
                    state.ServiceCommandsSensors[int.Parse(step.Arg(0))].SendRestart(ExpandTextToken(step.Arg(1)));
                    break;

                case "service_send_start":
                    state.ServiceCommandsSensors[int.Parse(step.Arg(0))].SendStart(ExpandTextToken(step.Arg(1)));
                    break;

                case "service_send_stop":
                    state.ServiceCommandsSensors[int.Parse(step.Arg(0))].SendStop(ExpandTextToken(step.Arg(1)));
                    break;

                case "service_send_update":
                    state.ServiceCommandsSensors[int.Parse(step.Arg(0))].SendUpdate(ExpandTextToken(step.Arg(1)));
                    break;

                case "service_send_update_version":
                    state.ServiceCommandsSensors[int.Parse(step.Arg(0))].SendUpdate(
                        ExpandTextToken(step.Arg(1)),
                        step.Arg(2),
                        step.TryArg(3, out var oldVersion) ? oldVersion : null);
                    break;

                case "create_timespan_sensor":
                    AddSensor(state, state.TimeSpanSensors, state.Collector.CreateTimeSensor(ExpandTextToken(step.Arg(0))));
                    break;

                case "create_version_sensor":
                    AddSensor(state, state.VersionSensors, state.Collector.CreateVersionSensor(ExpandTextToken(step.Arg(0))));
                    break;

                case "add_timespan":
                    state.TimeSpanSensors[int.Parse(step.Arg(0))]
                        .AddValue(TimeSpan.FromTicks(long.Parse(step.Arg(1))), ParseStatus(step.Arg(2)), ExpandTextToken(step.Arg(3)));
                    break;

                case "add_version":
                    state.VersionSensors[int.Parse(step.Arg(0))]
                        .AddValue(ParseVersion(step.Arg(1)), ParseStatus(step.Arg(2)), ExpandTextToken(step.Arg(3)));
                    break;

                // ---- Alert builder verbs (numeric enum args; see tests/conformance/README.md) ----
                case "alert_new":
                    state.CurrentAlert = new AlertBuilder { Kind = step.Arg(0) };
                    break;

                case "alert_condition":
                    state.CurrentAlert.AddCondition(
                        (AlertCombination)int.Parse(step.Arg(0)),
                        (AlertProperty)int.Parse(step.Arg(1)),
                        (AlertOperation)int.Parse(step.Arg(2)),
                        (TargetType)int.Parse(step.Arg(3)),
                        step.TryArg(4, out var conditionTarget) ? ExpandTextToken(conditionTarget) : null);
                    break;

                case "alert_notification":
                    state.CurrentAlert.Template = ExpandTextToken(step.Arg(0));
                    state.CurrentAlert.Destination = (AlertDestinationMode)int.Parse(step.Arg(1));
                    break;

                case "alert_icon":
                    state.CurrentAlert.Icon = ((AlertIcon)int.Parse(step.Arg(0))).ToUtf8();
                    break;

                case "alert_sensor_error":
                    state.CurrentAlert.Status = SensorStatus.Error;
                    break;

                case "alert_confirmation":
                    state.CurrentAlert.ConfirmationTicks = TimeSpan.FromMilliseconds(long.Parse(step.Arg(0))).Ticks;
                    break;

                case "alert_inactivity":
                    state.CurrentAlert.Inactivity = TimeSpan.FromMilliseconds(long.Parse(step.Arg(0)));
                    break;

                case "alert_disabled":
                    state.CurrentAlert.IsDisabled = true;
                    break;

                case "alert_stage":
                    state.PendingAlerts.Add(state.CurrentAlert);
                    state.CurrentAlert = null;
                    break;

                case "create_int_sensor_with_alerts":
                    AddSensor(state, state.IntSensors, state.Collector.CreateIntSensor(
                        ExpandTextToken(step.Arg(0)),
                        BuildInstantOptionsWithAlerts(state, long.Parse(step.Arg(1)), int.Parse(step.Arg(2)), ExpandTextToken(step.Arg(3)))));
                    break;

                case "set_sensor_description":
                    // sensor_index is the flat creation order, like dispose_sensor and the native driver.
                    Assert.True(
                        ((IDescribableSensor)state.Sensors[int.Parse(step.Arg(0))]).SetDescription(ExpandTextToken(step.Arg(1))),
                        "set_sensor_description failed");
                    break;

                case "create_last_int_sensor":
                    AddSensor(state, state.IntSensors, state.Collector.CreateLastValueIntSensor(step.Arg(0), int.Parse(step.Arg(1))));
                    break;

                case "create_last_bool_sensor":
                    AddSensor(state, state.BoolSensors, state.Collector.CreateLastValueBoolSensor(step.Arg(0), bool.Parse(step.Arg(1))));
                    break;

                case "create_last_double_sensor":
                    AddSensor(state, state.DoubleSensors, state.Collector.CreateLastValueDoubleSensor(
                        step.Arg(0),
                        double.Parse(step.Arg(1), CultureInfo.InvariantCulture)));
                    break;

                case "create_last_string_sensor":
                    AddSensor(state, state.StringSensors, state.Collector.CreateLastValueStringSensor(step.Arg(0), ExpandTextToken(step.Arg(1))));
                    break;

                case "create_int_sensors":
                    CreateIntSensors(state, int.Parse(step.Arg(0)), step.Arg(1));
                    break;

                case "create_mixed_instant_sensors":
                    CreateMixedInstantSensors(state, int.Parse(step.Arg(0)), step.Arg(1));
                    break;

                case "expect_create_int_sensor_rejected":
                    ExpectCreateRejected(() => state.Collector.CreateIntSensor(step.Arg(0)));
                    break;

                case "expect_create_last_int_sensor_rejected":
                    ExpectCreateRejected(() => state.Collector.CreateLastValueIntSensor(step.Arg(0), int.Parse(step.Arg(1))));
                    break;

                case "expect_create_last_bool_sensor_rejected":
                    ExpectCreateRejected(() => state.Collector.CreateLastValueBoolSensor(step.Arg(0), bool.Parse(step.Arg(1))));
                    break;

                case "expect_create_last_double_sensor_rejected":
                    ExpectCreateRejected(() => state.Collector.CreateLastValueDoubleSensor(
                        step.Arg(0),
                        ParseDouble(step.Arg(1))));
                    break;

                case "expect_create_last_string_sensor_rejected":
                    ExpectCreateRejected(() => state.Collector.CreateLastValueStringSensor(step.Arg(0), ExpandTextToken(step.Arg(1))));
                    break;

                case "add_int":
                    state.IntSensors[int.Parse(step.Arg(0))]
                        .AddValue(int.Parse(step.Arg(1)), ParseStatus(step.Arg(2)), ExpandTextToken(step.Arg(3)));
                    break;

                case "add_bool":
                    state.BoolSensors[int.Parse(step.Arg(0))]
                        .AddValue(bool.Parse(step.Arg(1)), ParseStatus(step.Arg(2)), ExpandTextToken(step.Arg(3)));
                    break;

                case "add_double":
                    state.DoubleSensors[int.Parse(step.Arg(0))]
                        .AddValue(ParseDouble(step.Arg(1)), ParseStatus(step.Arg(2)), ExpandTextToken(step.Arg(3)));
                    break;

                case "add_string":
                    state.StringSensors[int.Parse(step.Arg(0))]
                        .AddValue(ExpandTextToken(step.Arg(1)), ParseStatus(step.Arg(2)), ExpandTextToken(step.Arg(3)));
                    break;

                case "add_enum":
                    state.EnumSensors[int.Parse(step.Arg(0))]
                        .AddValue(int.Parse(step.Arg(1)), ParseStatus(step.Arg(2)), ExpandTextToken(step.Arg(3)));
                    break;

                case "expect_add_int_rejected":
                    ExpectAddRejected(
                        state,
                        () => state.IntSensors[int.Parse(step.Arg(0))]
                            .AddValue(int.Parse(step.Arg(1)), ParseRawStatus(step.Arg(2)), ExpandTextToken(step.Arg(3))));
                    break;

                case "expect_add_bool_rejected":
                    ExpectAddRejected(
                        state,
                        () => state.BoolSensors[int.Parse(step.Arg(0))]
                            .AddValue(bool.Parse(step.Arg(1)), ParseRawStatus(step.Arg(2)), ExpandTextToken(step.Arg(3))));
                    break;

                case "expect_add_double_rejected":
                    ExpectAddRejected(
                        state,
                        () => state.DoubleSensors[int.Parse(step.Arg(0))]
                            .AddValue(ParseDouble(step.Arg(1)), ParseRawStatus(step.Arg(2)), ExpandTextToken(step.Arg(3))));
                    break;

                case "expect_add_string_rejected":
                    ExpectAddRejected(
                        state,
                        () => state.StringSensors[int.Parse(step.Arg(0))]
                            .AddValue(ExpandTextToken(step.Arg(1)), ParseRawStatus(step.Arg(2)), ExpandTextToken(step.Arg(3))));
                    break;

                case "expect_add_enum_rejected":
                    ExpectAddRejected(
                        state,
                        () => state.EnumSensors[int.Parse(step.Arg(0))]
                            .AddValue(int.Parse(step.Arg(1)), ParseRawStatus(step.Arg(2)), ExpandTextToken(step.Arg(3))));
                    break;

                case "dispose_sensor":
                    DisposeSensor(state, int.Parse(step.Arg(0)));
                    break;

                case "add_int_sequence":
                    AddIntSequence(
                        state,
                        sensorCount: int.Parse(step.Arg(0)),
                        valuesPerSensor: int.Parse(step.Arg(1)),
                        startValue: int.Parse(step.Arg(2)),
                        status: ParseStatus(step.Arg(3)),
                        comment: ExpandTextToken(step.Arg(4)));
                    break;

                case "add_int_parallel":
                    await AddIntParallelAsync(
                        state,
                        workerCount: int.Parse(step.Arg(0)),
                        valuesPerWorker: int.Parse(step.Arg(1)),
                        sensorCount: int.Parse(step.Arg(2)),
                        status: ParseStatus(step.Arg(3)),
                        comment: ExpandTextToken(step.Arg(4))).ConfigureAwait(false);
                    break;

                case "add_mixed_instant_sequence":
                    AddMixedInstantSequence(
                        state,
                        setCount: int.Parse(step.Arg(0)),
                        valuesPerSet: int.Parse(step.Arg(1)),
                        startValue: int.Parse(step.Arg(2)),
                        status: ParseStatus(step.Arg(3)),
                        comment: ExpandTextToken(step.Arg(4)));
                    break;

                case "add_mixed_instant_parallel":
                    await AddMixedInstantParallelAsync(
                        state,
                        workerCount: int.Parse(step.Arg(0)),
                        valuesPerWorker: int.Parse(step.Arg(1)),
                        setCount: int.Parse(step.Arg(2)),
                        status: ParseStatus(step.Arg(3)),
                        comment: ExpandTextToken(step.Arg(4))).ConfigureAwait(false);
                    break;

                case "expect_conflicting_mixed_creates_rejected_parallel":
                    await ExpectConflictingMixedCreatesRejectedParallelAsync(
                        state,
                        workerCount: int.Parse(step.Arg(0)),
                        pathCount: int.Parse(step.Arg(1)),
                        pathPrefix: step.Arg(2)).ConfigureAwait(false);
                    break;

                case "repeat_start_stop_add":
                    await RepeatStartStopAddAsync(
                        state,
                        cycles: int.Parse(step.Arg(0)),
                        sensorIndex: int.Parse(step.Arg(1)),
                        status: ParseStatus(step.Arg(2)),
                        commentPrefix: ExpandTextToken(step.Arg(3))).ConfigureAwait(false);
                    break;

                case "expect_sent_count":
                    var timeout = step.TryArg(1, out var seconds)
                        ? TimeSpan.FromSeconds(int.Parse(seconds))
                        : TimeSpan.FromSeconds(2);

                    Assert.True(
                        await state.Sender.WaitForCountAsync(int.Parse(step.Arg(0)), timeout).ConfigureAwait(false),
                        $"Expected {step.Arg(0)} sent value(s), got {state.Sender.Values.Count}.");
                    break;

                case "expect_payload_contains":
                    Assert.Contains(step.Arg(1), PayloadText(PayloadAt(state, step.Arg(0))));
                    break;

                // Differential-fuzzer support: write every captured payload's canonical text,
                // one per line (LF, UTF-8 no BOM) — byte-comparable with the native driver dump.
                case "dump_payloads_to":
                    var dumpLines = state.Sender.Values.Select(PayloadText).ToList();
                    File.WriteAllText(
                        ExpandTextToken(step.Arg(0)),
                        dumpLines.Count == 0 ? string.Empty : string.Join("\n", dumpLines) + "\n",
                        new UTF8Encoding(false));
                    break;

                case "expect_registration_count":
                    var registrationTimeout = step.TryArg(1, out var registrationSeconds)
                        ? TimeSpan.FromSeconds(int.Parse(registrationSeconds))
                        : TimeSpan.FromSeconds(2);

                    Assert.True(
                        await state.Sender.WaitForRegistrationCountAsync(int.Parse(step.Arg(0)), registrationTimeout).ConfigureAwait(false),
                        $"Expected {step.Arg(0)} registration(s), got {state.Sender.Registrations.Count}.");
                    break;

                case "expect_registration_contains":
                    Assert.Contains(step.Arg(1), RegistrationText(RegistrationAt(state, step.Arg(0))));
                    break;

                // (#2118 part 4) A module reports its log folder: log_folder_contract.hsmtest.
                case "report_log_folder":
                    Assert.True(state.Collector.ReportLogFolder(ExpandTextToken(step.Arg(0))), "ReportLogFolder refused the folder.");
                    break;

                case "expect_report_log_folder_refused":
                    Assert.False(state.Collector.ReportLogFolder(ExpandTextToken(step.Arg(0))), "ReportLogFolder accepted the folder.");
                    break;

                // (#2118 part 5b) The folder with the kinds the module declares, four args per kind.
                case "report_log_folder_with_kinds":
                    Assert.True(state.Collector.ReportLogFolder(ExpandTextToken(step.Arg(0)), LogKindsFrom(step)), "ReportLogFolder refused the folder and kinds.");
                    break;

                case "expect_report_log_folder_with_kinds_refused":
                    Assert.False(state.Collector.ReportLogFolder(ExpandTextToken(step.Arg(0)), LogKindsFrom(step)), "ReportLogFolder accepted the folder and kinds.");
                    break;

                case "expect_log_folder_report_count":
                    var logFolderTimeout = step.TryArg(1, out var logFolderSeconds)
                        ? TimeSpan.FromSeconds(int.Parse(logFolderSeconds))
                        : TimeSpan.Zero;

                    Assert.True(
                        await state.Sender.WaitForLogFolderReportCountAsync(int.Parse(step.Arg(0)), logFolderTimeout).ConfigureAwait(false),
                        $"Expected {step.Arg(0)} log folder report(s), got {state.Sender.LogFolderReports.Count}.");
                    break;

                case "expect_log_folder_report_contains":
                    Assert.Contains(step.Arg(1), LogFolderText(LogFolderReportAt(state, step.Arg(0))));
                    break;

                case "expect_payload_not_contains":
                    Assert.DoesNotContain(step.Arg(1), PayloadText(PayloadAt(state, step.Arg(0))));
                    break;

                case "expect_comment_length":
                    Assert.Equal(int.Parse(step.Arg(1)), state.Sender.Values[int.Parse(step.Arg(0))].Comment?.Length ?? 0);
                    break;

                case "expect_time_marker_comments":
                    ExpectTimeMarkerComments(state, prefix: step.Arg(0), expected: int.Parse(step.Arg(1)));
                    break;

                case "expect_all_payloads_contain":
                    Assert.All(state.Sender.Values, value => Assert.Contains(step.Arg(0), PayloadText(value)));
                    break;

                case "expect_payload_value_sequence":
                    ExpectPayloadValueSequence(
                        state,
                        startPayloadIndex: int.Parse(step.Arg(0)),
                        count: int.Parse(step.Arg(1)),
                        startValue: int.Parse(step.Arg(2)));
                    break;

                case "expect_payload_type_counts":
                    ExpectPayloadTypeCounts(
                        state,
                        boolCount: int.Parse(step.Arg(0)),
                        intCount: int.Parse(step.Arg(1)),
                        doubleCount: int.Parse(step.Arg(2)),
                        stringCount: int.Parse(step.Arg(3)),
                        enumCount: int.Parse(step.Arg(4)));
                    break;

                case "create_collector_with_limits":
                    state.Sender = new RecordingSender();
                    state.Collector = CreateCollector(
                        state.Sender,
                        maxQueueSize: int.Parse(step.Arg(0)),
                        maxValuesInPackage: int.Parse(step.Arg(1)),
                        collectPeriodMs: int.Parse(step.Arg(2)));
                    break;

                case "create_int_bar_sensor":
                    AddSensor(state, state.IntBarSensors, state.Collector.CreateIntBarSensor(
                        step.Arg(0),
                        BuildConformanceBarOptions(int.Parse(step.Arg(1)), int.Parse(step.Arg(2)))));
                    break;

                case "create_double_bar_sensor":
                    AddSensor(state, state.DoubleBarSensors, state.Collector.CreateDoubleBarSensor(
                        step.Arg(0),
                        BuildConformanceBarOptions(int.Parse(step.Arg(1)), int.Parse(step.Arg(2)), int.Parse(step.Arg(3)))));
                    break;

                case "create_failing_metric_sensor":
                {
                    // #1426: a Double monitoring sensor whose read fails EVERY tick with the fixture's
                    // message. Native binds a metric source that answers HSM_METRIC_READ_SAMPLE_ERROR;
                    // here GetValue throws, which is the same seam — MonitoringSensorBase.BuildSensorValue
                    // routes it to HandleException (the error channel) and posts the default value with
                    // SensorStatus.Error and the message as the comment.
                    var failingProcessor = GetDataProcessor(state.Collector);
                    var failingOptions = new MonitoringInstantSensorOptions
                    {
                        PostDataPeriod = TimeSpan.FromMilliseconds(long.Parse(step.Arg(1))),
                        ComputerName = state.Collector.ComputerName,
                        Module = state.Collector.Module,
                        Path = step.Arg(0),
                        Type = SensorType.DoubleSensor,
                        DataProcessor = failingProcessor,
                    };
                    var failing = failingProcessor.SensorStorage.Register(
                        new ConformanceFailingSensor(failingOptions, ExpandTextToken(step.Arg(2))));
                    state.Sensors.Add(failing);
                    break;
                }

                case "create_disk_prediction_sensor":
                {
                    // #1426: the real FreeDiskSpacePredictionBase over a scripted free-space series, with
                    // fixture-sized periods (the catalog runs 5 min posts / 30 s sampling / 6 calibration
                    // requests). Native drives the same math from disk_prediction.hpp.
                    var predictionProcessor = GetDataProcessor(state.Collector);
                    var predictionOptions = new DiskSensorOptions
                    {
                        CalibrationRequests = int.Parse(step.Arg(1)),
                        PostDataPeriod = TimeSpan.FromMilliseconds(long.Parse(step.Arg(2))),
                        SpaceCheckPeriod = TimeSpan.FromMilliseconds(long.Parse(step.Arg(3))),
                        ComputerName = state.Collector.ComputerName,
                        Module = state.Collector.Module,
                        Path = step.Arg(0),
                        Type = SensorType.TimeSpanSensor,
                        DataProcessor = predictionProcessor,
                    };
                    var diskInfo = new ScriptedDiskInfo(ParseDouble(step.Arg(4)), ParseDouble(step.Arg(5)));
                    var prediction = predictionProcessor.SensorStorage.Register(
                        new ConformanceDiskPredictionSensor(predictionOptions, diskInfo));
                    state.Sensors.Add(prediction);
                    break;
                }

                case "create_int_bar_sensor_with_partial_posts":
                    // #1428: a PublicBarMonitoringSensor with a live tick and post period — the base of the
                    // managed queue-diagnostic bars (BaseQueueInfoSensor) and the per-interface network bars.
                    AddSensor(state, state.IntBarSensors, state.Collector.CreateIntBarSensor(
                        step.Arg(0),
                        new BarSensorOptions
                        {
                            BarPeriod = TimeSpan.FromMilliseconds(long.Parse(step.Arg(1))),
                            BarTickPeriod = TimeSpan.FromMilliseconds(long.Parse(step.Arg(2))),
                            PostDataPeriod = TimeSpan.FromMilliseconds(long.Parse(step.Arg(3))),
                        }));
                    break;

                case "create_sampled_double_bar_sensor":
                {
                    // #1428: the machinery behind the metric-driven default bars (CollectableBarMonitoringSensorBase:
                    // sample every BarTickPeriod into a BarPeriod bar, post a partial every PostDataPeriod) with a
                    // driver-owned source whose n-th sample is n, registered like the default prototypes are.
                    var dataProcessor = GetDataProcessor(state.Collector);
                    var sampledOptions = new BarSensorOptions
                    {
                        BarPeriod = TimeSpan.FromMilliseconds(long.Parse(step.Arg(1))),
                        BarTickPeriod = TimeSpan.FromMilliseconds(long.Parse(step.Arg(2))),
                        PostDataPeriod = TimeSpan.FromMilliseconds(long.Parse(step.Arg(3))),
                        Precision = int.Parse(step.Arg(4)),
                        ComputerName = state.Collector.ComputerName,
                        Module = state.Collector.Module,
                        Path = step.Arg(0),
                        Type = SensorType.DoubleBarSensor,
                        DataProcessor = dataProcessor,
                    };
                    var sampled = (ConformanceSampledBarSensor)dataProcessor.SensorStorage.Register(new ConformanceSampledBarSensor(sampledOptions));
                    state.Sensors.Add(sampled);
                    break;
                }

                case "create_double_bar_sensor_full_options":
                {
                    // Arg(6) display_unit is ignored: BarSensorOptions is SensorOptions<NoDisplayUnit>,
                    // so bars register DisplayUnit:null (fixtures pass -1 there).
                    var inert = TimeSpan.FromDays(365);
                    var barOptions = new BarSensorOptions
                    {
                        BarPeriod = TimeSpan.FromMilliseconds(long.Parse(step.Arg(1))),
                        PostDataPeriod = long.Parse(step.Arg(2)) <= 0 ? inert : TimeSpan.FromMilliseconds(long.Parse(step.Arg(2))),
                        BarTickPeriod = inert,
                        Precision = int.Parse(step.Arg(3)),
                        TTL = long.Parse(step.Arg(4)) > 0 ? TimeSpan.FromMilliseconds(long.Parse(step.Arg(4))) : (TimeSpan?)null,
                        SensorUnit = int.Parse(step.Arg(5)) >= 0 ? (Unit)int.Parse(step.Arg(5)) : (Unit?)null,
                        KeepHistory = long.Parse(step.Arg(7)) > 0 ? TimeSpan.FromMilliseconds(long.Parse(step.Arg(7))) : (TimeSpan?)null,
                        SelfDestroy = long.Parse(step.Arg(8)) > 0 ? TimeSpan.FromMilliseconds(long.Parse(step.Arg(8))) : (TimeSpan?)null,
                        Statistics = int.Parse(step.Arg(9)) >= 0 ? (StatisticsOptions)int.Parse(step.Arg(9)) : StatisticsOptions.None,
                        IsSingletonSensor = ParseTriBool(step.Arg(10)),
                        AggregateData = ParseTriBool(step.Arg(11)),
                        EnableForGrafana = ParseTriBool(step.Arg(12)),
                        IsComputerSensor = bool.Parse(step.Arg(13)),
                        SensorLocation = (SensorLocation)int.Parse(step.Arg(14)),
                        Description = ExpandTextToken(step.Arg(15)),
                        // Optional trailing DefaultAlertsOptions bitmask (absent => None).
                        DefaultAlertsOptions = step.TryArg(16, out var barDao) ? (DefaultAlertsOptions)long.Parse(barDao) : DefaultAlertsOptions.None,
                    };
                    AddSensor(state, state.DoubleBarSensors, state.Collector.CreateDoubleBarSensor(step.Arg(0), barOptions));
                    break;
                }

                case "add_bar_int":
                    state.IntBarSensors[int.Parse(step.Arg(0))].AddValue(int.Parse(step.Arg(1)));
                    break;

                case "add_bar_double":
                    state.DoubleBarSensors[int.Parse(step.Arg(0))].AddValue(ParseDouble(step.Arg(1)));
                    break;

                case "add_bar_int_sequence":
                    AddBarIntSequence(
                        state,
                        barIndex: int.Parse(step.Arg(0)),
                        count: int.Parse(step.Arg(1)),
                        startValue: int.Parse(step.Arg(2)),
                        valueStep: int.Parse(step.Arg(3)));
                    break;

                case "add_bar_int_parallel":
                    await AddBarIntParallelAsync(
                        state,
                        barIndex: int.Parse(step.Arg(0)),
                        workerCount: int.Parse(step.Arg(1)),
                        valuesPerWorker: int.Parse(step.Arg(2)),
                        startValue: int.Parse(step.Arg(3))).ConfigureAwait(false);
                    break;

                case "add_int_bar_partial":
                    state.IntBarSensors[int.Parse(step.Arg(0))].AddPartial(
                        min: int.Parse(step.Arg(1)),
                        max: int.Parse(step.Arg(2)),
                        mean: int.Parse(step.Arg(3)),
                        first: int.Parse(step.Arg(4)),
                        last: int.Parse(step.Arg(5)),
                        count: int.Parse(step.Arg(6)));
                    break;

                case "add_double_bar_partial":
                    state.DoubleBarSensors[int.Parse(step.Arg(0))].AddPartial(
                        min: ParseDouble(step.Arg(1)),
                        max: ParseDouble(step.Arg(2)),
                        mean: ParseDouble(step.Arg(3)),
                        first: ParseDouble(step.Arg(4)),
                        last: ParseDouble(step.Arg(5)),
                        count: int.Parse(step.Arg(6)));
                    break;

                case "sleep_ms":
                    await Task.Delay(int.Parse(step.Arg(0))).ConfigureAwait(false);
                    break;

                case "set_sender_fail_next":
                    state.Sender.FailNext(int.Parse(step.Arg(0)));
                    break;

                case "set_sender_hang":
                    state.Sender.HangSends();
                    break;

                // (#1480) Wait until a data send is parked in the hang: its package has left the queue.
                case "wait_sender_parked":
                {
                    var parkedBy = DateTime.UtcNow + TimeSpan.FromSeconds(int.Parse(step.Arg(0)));
                    while (state.Sender.ParkedSends == 0 && DateTime.UtcNow < parkedBy)
                        await Task.Delay(5).ConfigureAwait(false);

                    Assert.True(state.Sender.ParkedSends > 0, "No data send was parked in the hang.");
                    break;
                }

                // (#1480) Lift the hang: a parked send continues (and consumes a charged fail token),
                // later sends are no longer blocked.
                case "release_sender_hang":
                    state.Sender.ReleaseHangs();
                    break;

                // ---- the stop drain (#1751): stop_drain_contract, stop_drain_registration_contract ----

                // The terminal stop. Synchronous in the collector's API; the case goes on when it returns.
                case "dispose":
                    state.Collector.Dispose();
                    break;

                // A data send blocks until the collector cancels it; that cancellation ends the hang.
                case "set_sender_hang_until_cancelled":
                    state.Sender.HangSendsUntilCancelled();
                    break;

                // What the sender does with every send of every kind from now on: up, down, hung.
                case "set_sender_mode":
                    state.Sender.SetMode(step.Arg(0));
                    break;

                // A collector whose registrations reach the sender of the case. Here that is the
                // recording sender: an IDataSender is sent the registrations as command sends.
                case "create_collector_sending_registrations":
                    state.Sender = new RecordingSender();
                    state.Collector = CreateCollector(
                        state.Sender,
                        maxValuesInPackage: int.Parse(step.Arg(0)),
                        collectPeriodMs: int.Parse(step.Arg(1)),
                        requestTimeoutMs: int.Parse(step.Arg(2)));
                    break;

                // The sends of one kind the collector has started so far, whatever became of them.
                case "expect_send_attempts":
                {
                    var kind = ParseSendKind(step.Arg(0));
                    var expectedAttempts = int.Parse(step.Arg(1));

                    if (step.TryArg(2, out var attemptsSeconds))
                    {
                        var attemptsBy = DateTime.UtcNow + TimeSpan.FromSeconds(int.Parse(attemptsSeconds));
                        while (state.Sender.Sends.Count(sent => sent == kind) != expectedAttempts && DateTime.UtcNow < attemptsBy)
                            await Task.Delay(10).ConfigureAwait(false);
                    }

                    var attempts = state.Sender.Sends.Count(sent => sent == kind);
                    Assert.True(attempts == expectedAttempts, $"Expected {expectedAttempts} {kind} send(s) started, got {attempts}.");
                    break;
                }

                // Every send the collector has started so far, by kind, in the order of their start.
                case "expect_sends":
                {
                    var expectedSends = step.Arg(0).Split(',').Select(ParseSendKind).ToArray();
                    var sends = state.Sender.Sends;

                    Assert.True(
                        expectedSends.SequenceEqual(sends),
                        $"Expected the sends [{string.Join(", ", expectedSends)}], got [{string.Join(", ", sends)}].");
                    break;
                }

                // (#1750) Of the registrations the sender delivered (a send it accepted), the last
                // one of the sensor whose path ends with the suffix: what the server holds of it.
                // The recording sender keeps the registrations of accepted command sends only.
                case "expect_last_delivered_registration":
                {
                    var delivered = state.Sender.Registrations
                        .Where(registration => registration.Path != null && registration.Path.EndsWith(step.Arg(0), StringComparison.Ordinal))
                        .ToList();

                    Assert.True(delivered.Count > 0, $"No registration of a path ending with '{step.Arg(0)}' was delivered.");

                    var description = delivered[delivered.Count - 1].Description;
                    Assert.True(
                        description == step.Arg(1),
                        $"The last delivered registration of '{step.Arg(0)}' has the description '{description ?? "null"}', expected '{step.Arg(1)}'.");
                    break;
                }

                // (#1480) Sum of the values in the bars of one sensor: Mean x Count of the LAST payload
                // of each OpenTime, over the bars whose Path ends with the suffix.
                case "expect_bar_sum":
                {
                    var sum = state.Sender.Values
                        .OfType<BarSensorValueBase>()
                        .Where(bar => bar.Path != null && bar.Path.EndsWith(step.Arg(0), StringComparison.Ordinal))
                        .GroupBy(bar => bar.OpenTime)
                        .Select(group => group.Last())
                        .Sum(bar => GetBarNumericField(bar, "mean") * bar.Count);

                    Assert.True(
                        Math.Abs(sum - ParseDouble(step.Arg(1))) < 1e-9,
                        $"Bar sum for '{step.Arg(0)}': expected {step.Arg(1)}, got {sum}.");
                    break;
                }

                case "stop_expect_under_ms":
                    var stopTimer = Stopwatch.StartNew();
                    await state.Collector.Stop().ConfigureAwait(false);
                    stopTimer.Stop();

                    Assert.True(
                        stopTimer.ElapsedMilliseconds < long.Parse(step.Arg(0)),
                        $"Stop took {stopTimer.ElapsedMilliseconds} ms, expected under {step.Arg(0)} ms.");
                    break;

                case "expect_bar_field":
                    ExpectBarField(state, int.Parse(step.Arg(0)), step.Arg(1), step.Arg(2));
                    break;

                case "expect_bar_open_close_aligned":
                    ExpectBarAligned(BarAt(state, int.Parse(step.Arg(0))), long.Parse(step.Arg(1)));
                    break;

                case "expect_all_bars_aligned":
                    ExpectAllBarsAligned(state, long.Parse(step.Arg(0)));
                    break;

                case "expect_bar_open_times_increasing":
                    ExpectBarOpenTimesIncreasing(state);
                    break;

                case "expect_bar_open_times_nondecreasing":
                    ExpectBarOpenTimesNondecreasing(state);
                    break;

                case "expect_partial_bars_accumulate":
                    ExpectPartialBarsAccumulate(state);
                    break;

                case "expect_bar_posts_sharing_open_time_at_least":
                {
                    var bars = state.Sender.Values.OfType<BarSensorValueBase>().ToArray();
                    var largest = bars.Length == 0 ? 0 : bars.GroupBy(bar => bar.OpenTime).Max(group => group.Count());
                    Assert.True(largest >= int.Parse(step.Arg(0)), $"Expected at least {step.Arg(0)} bar posts sharing one OpenTime, got {largest}.");
                    break;
                }

                case "expect_distinct_bar_open_times_at_least":
                {
                    var distinct = state.Sender.Values.OfType<BarSensorValueBase>().Select(bar => bar.OpenTime).Distinct().Count();
                    Assert.True(distinct >= int.Parse(step.Arg(0)), $"Expected at least {step.Arg(0)} distinct bar OpenTimes, got {distinct}.");
                    break;
                }

                case "expect_bar_count_total":
                    Assert.Equal(
                        int.Parse(step.Arg(0)),
                        state.Sender.Values.OfType<BarSensorValueBase>().Sum(bar => bar.Count));
                    break;

                case "expect_sent_count_between":
                    await ExpectSentCountBetweenAsync(
                        state,
                        min: int.Parse(step.Arg(0)),
                        max: int.Parse(step.Arg(1)),
                        timeout: TimeSpan.FromSeconds(int.Parse(step.Arg(2)))).ConfigureAwait(false);
                    break;

                case "expect_each_value_once":
                    ExpectEachValueOnce(state, startValue: int.Parse(step.Arg(0)), count: int.Parse(step.Arg(1)));
                    break;

                case "create_rate_sensor":
                    AddSensor(state, state.RateSensors, state.Collector.CreateRateSensor(
                        step.Arg(0),
                        new RateSensorOptions { PostDataPeriod = TimeSpan.FromMilliseconds(int.Parse(step.Arg(1))) }));
                    break;

                case "create_rate_sensor_full_options":
                {
                    var rateOptions = new RateSensorOptions
                    {
                        PostDataPeriod = TimeSpan.FromMilliseconds(long.Parse(step.Arg(1))),
                        TTL = long.Parse(step.Arg(2)) > 0 ? TimeSpan.FromMilliseconds(long.Parse(step.Arg(2))) : (TimeSpan?)null,
                        DisplayUnit = int.Parse(step.Arg(4)) >= 0 ? (RateDisplayUnit)int.Parse(step.Arg(4)) : (RateDisplayUnit?)null,
                        KeepHistory = long.Parse(step.Arg(5)) > 0 ? TimeSpan.FromMilliseconds(long.Parse(step.Arg(5))) : (TimeSpan?)null,
                        SelfDestroy = long.Parse(step.Arg(6)) > 0 ? TimeSpan.FromMilliseconds(long.Parse(step.Arg(6))) : (TimeSpan?)null,
                        Statistics = int.Parse(step.Arg(7)) >= 0 ? (StatisticsOptions)int.Parse(step.Arg(7)) : StatisticsOptions.None,
                        IsSingletonSensor = ParseTriBool(step.Arg(8)),
                        AggregateData = ParseTriBool(step.Arg(9)),
                        EnableForGrafana = ParseTriBool(step.Arg(10)),
                        IsComputerSensor = bool.Parse(step.Arg(11)),
                        SensorLocation = (SensorLocation)int.Parse(step.Arg(12)),
                        Description = ExpandTextToken(step.Arg(13)),
                        // Optional trailing DefaultAlertsOptions bitmask (absent => None).
                        DefaultAlertsOptions = step.TryArg(14, out var rateDao) ? (DefaultAlertsOptions)long.Parse(rateDao) : DefaultAlertsOptions.None,
                    };
                    // RateSensorOptions ctor sets SensorUnit = ValueInSecond; override ONLY when the
                    // fixture specifies a unit (>= 0) so the -1 sentinel preserves the 3000 default —
                    // mirrors the native unit < 0 => ValueInSecond rate default.
                    if (int.Parse(step.Arg(3)) >= 0)
                        rateOptions.SensorUnit = (Unit)int.Parse(step.Arg(3));
                    AddSensor(state, state.RateSensors, state.Collector.CreateRateSensor(ExpandTextToken(step.Arg(0)), rateOptions));
                    break;
                }

                case "add_rate":
                    state.RateSensors[int.Parse(step.Arg(0))]
                        .AddValue(ParseDouble(step.Arg(1)), ParseStatus(step.Arg(2)), ExpandTextToken(step.Arg(3)));
                    break;

                case "add_rate_raw":
                    state.RateSensors[int.Parse(step.Arg(0))]
                        .AddValue(ParseDouble(step.Arg(1)), ParseRawStatus(step.Arg(2)), ExpandTextToken(step.Arg(3)));
                    break;

                case "create_function_int_sensor":
                    var functionConstant = int.Parse(step.Arg(2));
                    AddSensor(state, state.FunctionSensors, state.Collector.CreateFunctionSensor(
                        step.Arg(0),
                        () => functionConstant,
                        new FunctionSensorOptions { PostDataPeriod = TimeSpan.FromMilliseconds(int.Parse(step.Arg(1))) }));
                    break;

                case "create_values_function_int_sum_sensor":
                    AddSensor(state, state.ValuesFunctionSensors, state.Collector.CreateValuesFunctionSensor<int, int>(
                        step.Arg(0),
                        values => values.Sum(),
                        new ValuesFunctionSensorOptions
                        {
                            PostDataPeriod = TimeSpan.FromMilliseconds(int.Parse(step.Arg(1))),
                            MaxCacheSize = int.Parse(step.Arg(2)),
                        }));
                    break;

                case "add_function_value":
                    state.ValuesFunctionSensors[int.Parse(step.Arg(0))].AddValue(int.Parse(step.Arg(1)));
                    break;

                case "create_file_sensor":
                    AddSensor(state, state.FileSensors, state.Collector.CreateFileSensor(
                        step.Arg(0),
                        new FileSensorOptions { DefaultFileName = step.Arg(1), Extension = step.Arg(2) }));
                    break;

                case "add_file_value":
                    state.FileSensors[int.Parse(step.Arg(0))]
                        .AddValue(ExpandTextToken(step.Arg(1)), ParseStatus(step.Arg(2)), ExpandTextToken(step.Arg(3)));
                    break;

                case "expect_eventually_payload_contains":
                    await ExpectEventuallyPayloadContainsAsync(
                        state,
                        substring: step.Arg(0),
                        timeout: TimeSpan.FromSeconds(int.Parse(step.Arg(1)))).ConfigureAwait(false);
                    break;

                case "expect_eventually_value_above":
                    await ExpectEventuallyValueAboveAsync(
                        state,
                        threshold: ParseDouble(step.Arg(0)),
                        timeout: TimeSpan.FromSeconds(int.Parse(step.Arg(1)))).ConfigureAwait(false);
                    break;

                case "expect_no_new_payloads_for_ms":
                    var payloadBaseline = state.Sender.Values.Count;
                    await Task.Delay(int.Parse(step.Arg(0))).ConfigureAwait(false);
                    Assert.Equal(payloadBaseline, state.Sender.Values.Count);
                    break;

                case "enable_top_cpu_sensors":
                    // (#1179) count|min_percent|period_ms — Windows-only; no-op on other platforms
                    // so the fixture file can be parsed cross-platform without an unsupported marker.
                    if (DataCollector.IsWindowsOS)
                        state.Collector.Windows.AddTopCpuProcessesSensors(
                            count: int.Parse(step.Arg(0)),
                            minPercent: ParseDouble(step.Arg(1)),
                            period: TimeSpan.FromMilliseconds(int.Parse(step.Arg(2))));
                    break;

                case "enable_network_interface_speed_sensors":
                    // (#1189) period_ms — Windows-only; no-op on other platforms so the fixture
                    // parses cross-platform without an unsupported marker.
                    if (DataCollector.IsWindowsOS)
                        state.Collector.Windows.AddNetworkInterfacesSpeed();
                    break;

                // ---- the collector session as the transport (#1660 step 3) ----

                case "create_collector_on_session":
                    state.Collector = CreateCollectorOnSession(
                        SessionServer(state),
                        maxValuesInPackage: int.Parse(step.Arg(0)),
                        collectPeriodMs: int.Parse(step.Arg(1)),
                        requestTimeoutMs: int.Parse(step.Arg(2)),
                        directives: state.Directives,
                        tune: options => ConfigureLargeFiles(state, options));
                    state.SessionStep = step;
                    ConfigureFileConnection(state);
                    WatchTableConnectionAtSessionClose(state, (HSMDataCollector.Client.Session.SessionDataSender)OptionsOf(state.Collector).DataSender);
                    break;

                case "session_server_push_directive":
                    Assert.True(SessionServer(state).PushDirective(step.Arg(0)) > 0, "session_server_push_directive: no session is open.");
                    break;

                case "session_server_push_frame":
                    Assert.True(SessionServer(state).Push(step.Arg(0)) > 0, "session_server_push_frame: no session is open.");
                    break;

                case "expect_directives_received":
                {
                    var expected = int.Parse(step.Arg(0));

                    await PollAsync(() => state.Directives.Count >= expected, step.Arg(1)).ConfigureAwait(false);

                    Assert.True(state.Directives.Count == expected,
                                $"Expected {expected} directive(s) at the collector, got {state.Directives.Count}: {string.Join(" | ", state.Directives)}");
                    break;
                }

                case "expect_directive_received":
                {
                    var index = int.Parse(step.Arg(0));
                    var received = state.Directives.ToArray();

                    Assert.True(index < received.Length, $"expect_directive_received: only {received.Length} directive(s) arrived, no #{index}.");
                    Assert.Equal(step.Arg(1), received[index]);
                    break;
                }

                case "session_server_hello":
                    SessionServer(state).MaxFrameBytes = int.Parse(step.Arg(0));
                    SessionServer(state).HeartbeatSeconds = int.Parse(step.Arg(1));
                    break;

                case "session_server_refuse_upgrades":
                    SessionServer(state).RefuseUpgrades(int.Parse(step.Arg(0)));
                    break;

                case "session_server_accept_upgrades":
                    SessionServer(state).AcceptUpgrades();
                    break;

                case "session_server_ack":
                    Assert.True(step.Arg(0) == "list" || step.Arg(0) == "commands", $"session_server_ack: unknown op '{step.Arg(0)}'.");
                    Assert.True(int.Parse(step.Arg(1)) > 0, "session_server_ack: 0 is no status; session_server_stay_silent leaves a request without an ack.");
                    SessionServer(state).AckWith(step.Arg(0), int.Parse(step.Arg(1)));
                    break;

                case "session_server_ack_containing":
                    Assert.True(step.Arg(0) == "list" || step.Arg(0) == "commands", $"session_server_ack_containing: unknown op '{step.Arg(0)}'.");
                    Assert.True(int.Parse(step.Arg(2)) > 0, "session_server_ack_containing: 0 is no status.");
                    Assert.True(step.ArgCount == 4 || (step.ArgCount == 6 && step.Arg(2) == "200"), "session_server_ack_containing: the per-path error is a path and a text, of a 200.");
                    SessionServer(state).AckRequestsContaining(step.Arg(0), step.Arg(1), int.Parse(step.Arg(2)), int.Parse(step.Arg(3)),
                                                               step.TryArg(4, out var errorPath) ? errorPath : null, step.TryArg(5, out var pathError) ? pathError : null);
                    break;

                // (#2118) The pauses between the attempts of a log folder report: the first and the longest, in ms.
                case "log_folder_retry_delays":
                    state.Collector.LogFolderReporter.FirstRetryDelay = TimeSpan.FromMilliseconds(int.Parse(step.Arg(0)));
                    state.Collector.LogFolderReporter.MaxRetryDelay = TimeSpan.FromMilliseconds(int.Parse(step.Arg(1)));
                    break;

                case "log_folder_report_waits_for_the_stop":
                    state.Collector.LogFolderReporter.HoldAttemptsForTests = true;
                    break;

                case "session_server_stay_silent":
                    SessionServer(state).StaySilentFor(int.Parse(step.Arg(0)));
                    break;

                case "session_server_stay_silent_on_list":
                    SessionServer(state).StaySilentOnListContaining(step.Arg(0), int.Parse(step.Arg(1)));
                    break;

                case "stop_waits_before_value_loops_for_list":
                {
                    // text|timeout_ms (#2013): the next stops, right before they stop the loops of the value queues (which
                    // still send), wait until the server has a list request that contains the text, at most the timeout;
                    // then a session_server_stay_silent_on_list still armed is lifted.
                    var server = SessionServer(state);
                    var text = step.Arg(0);
                    var holdFor = TimeSpan.FromMilliseconds(int.Parse(step.Arg(1)));

                    state.Collector.BeforeQueueLoopsStopForTests = () => Task.Run(() =>
                    {
                        SpinWait.SpinUntil(() => server.Requests.Any(r => r.Op == "list" && r.Frame.Contains(text)), holdFor);
                        server.StaySilentOnListContaining(text, 0);
                    });
                    break;
                }

                case "session_server_stop_answering_pings":
                    SessionServer(state).StopAnsweringPings();
                    break;

                case "session_server_drop_sessions":
                    SessionServer(state).DropSessions();
                    break;

                case "session_server_close_sessions":
                    SessionServer(state).CloseSessions(int.Parse(step.Arg(0)));
                    break;

                case "session_http_request":
                {
                    // The driver's own request, not the collector's: it puts on the server's
                    // record what expect_no_http_requests looks for.
                    var server = SessionServer(state);

                    using (var client = new System.Net.Http.HttpClient())
                    using (await client.GetAsync($"{server.ServerAddress}:{server.Port}/api/sensors/list").ConfigureAwait(false)) { }

                    break;
                }

                case "expect_session_pings_at_least":
                {
                    var server = SessionServer(state);
                    var expected = int.Parse(step.Arg(0));

                    Assert.True(await PollAsync(() => server.Pings >= expected, step.Arg(1)).ConfigureAwait(false),
                                $"Expected at least {expected} heartbeat(s) from the collector, got {server.Pings}.");
                    break;
                }

                case "expect_session_count":
                {
                    var server = SessionServer(state);
                    var expected = int.Parse(step.Arg(0));

                    Assert.True(await PollAsync(() => server.Sessions == expected, step.Arg(1)).ConfigureAwait(false),
                                $"Expected {expected} session(s), got {server.Sessions}.");
                    break;
                }

                case "expect_session_count_at_least":
                {
                    var server = SessionServer(state);
                    var expected = int.Parse(step.Arg(0));

                    Assert.True(await PollAsync(() => server.Sessions >= expected, step.Arg(1)).ConfigureAwait(false),
                                $"Expected at least {expected} session(s), got {server.Sessions}.");
                    break;
                }

                case "expect_refused_upgrades_at_least":
                {
                    var server = SessionServer(state);
                    var expected = int.Parse(step.Arg(0));

                    Assert.True(await PollAsync(() => server.RefusedUpgrades >= expected, step.Arg(1)).ConfigureAwait(false),
                                $"Expected at least {expected} refused upgrade(s), got {server.RefusedUpgrades}.");
                    break;
                }

                case "expect_session_ints_once":
                {
                    var server = SessionServer(state);
                    var expected = Enumerable.Range(int.Parse(step.Arg(0)), int.Parse(step.Arg(1))).ToList();

                    // Polled until every value is there; exactly-once is then read off the same snapshot.
                    await PollAsync(() => !expected.Except(SessionDeliveredInts(server)).Any(), step.Arg(2)).ConfigureAwait(false);

                    var delivered = SessionDeliveredInts(server);

                    foreach (var value in expected)
                        Assert.True(delivered.Count(v => v == value) == 1,
                                    $"Expected int value {value} delivered once on the session, got {delivered.Count(v => v == value)} time(s). Delivered: {string.Join(",", delivered)}");
                    break;
                }

                case "expect_session_accepted_contains":
                {
                    var server = SessionServer(state);
                    var op = step.Arg(0);
                    var text = ExpandTextToken(step.Arg(1));

                    Assert.True(await PollAsync(() => server.Accepted.Any(r => r.Op == op && r.Frame.Contains(text)), step.Arg(2)).ConfigureAwait(false),
                                $"No accepted {op} request contains: {text}");
                    break;
                }

                case "expect_session_requests_containing":
                {
                    var server = SessionServer(state);
                    var op = step.Arg(0);
                    var text = ExpandTextToken(step.Arg(1));
                    var expected = int.Parse(step.Arg(2));
                    Func<int> count = () => server.Requests.Count(r => r.Op == op && r.Frame.Contains(text));

                    await PollAsync(() => count() == expected, step.Arg(3)).ConfigureAwait(false);

                    Assert.True(count() == expected, $"Expected {expected} {op} request(s) containing '{text}', got {count()}.");
                    break;
                }

                case "expect_session_requests_containing_at_least":
                {
                    var server = SessionServer(state);
                    var op = step.Arg(0);
                    var text = ExpandTextToken(step.Arg(1));
                    var expected = int.Parse(step.Arg(2));
                    Func<int> count = () => server.Requests.Count(r => r.Op == op && r.Frame.Contains(text));

                    Assert.True(await PollAsync(() => count() >= expected, step.Arg(3)).ConfigureAwait(false),
                                $"Expected at least {expected} {op} request(s) containing '{text}', got {count()}.");
                    break;
                }

                case "expect_session_no_request_contains":
                {
                    var text = ExpandTextToken(step.Arg(0));

                    Assert.DoesNotContain(SessionServer(state).Requests, r => r.Frame.Contains(text));
                    break;
                }

                case "expect_session_frames_fit":
                {
                    var limit = int.Parse(step.Arg(0));

                    foreach (var request in SessionServer(state).Requests)
                        Assert.True(Encoding.UTF8.GetByteCount(request.Frame) <= limit,
                                    $"A {request.Op} frame of {Encoding.UTF8.GetByteCount(request.Frame)} bytes is over the limit of {limit}.");
                    break;
                }

                case "expect_no_http_requests":
                    Assert.True(SessionServer(state).HttpRequests.Count == 0,
                                "The collector made HTTP requests: " + string.Join(", ", SessionServer(state).HttpRequests));
                    break;

                case "expect_session_upgrade_header":
                {
                    Assert.True(SessionServer(state).Sessions > 0, "expect_session_upgrade_header: no upgrade has been accepted yet.");

                    var headers = SessionServer(state).UpgradeHeaders;

                    Assert.True(headers.TryGetValue(step.Arg(0), out var actual), $"The upgrade carried no {step.Arg(0)} header.");
                    Assert.Equal(step.Arg(1), actual);
                    break;
                }

                case "expect_session_close_code":
                {
                    var server = SessionServer(state);
                    var expected = int.Parse(step.Arg(0));

                    Assert.True(await PollAsync(() => server.Closes.Count > 0 && server.Closes.Last() == expected, step.Arg(1)).ConfigureAwait(false),
                                $"The last close frame of the collector does not carry {expected}. Close codes: " + string.Join(",", server.Closes));
                    break;
                }

                case "expect_session_closed_normally":
                {
                    var server = SessionServer(state);

                    // The last close, not any close: an earlier session of the case may have been
                    // ended by the collector for a reason of its own.
                    Assert.True(await PollAsync(() => server.Closes.Count > 0 && server.Closes.Last() == 1000, "5").ConfigureAwait(false),
                                "The collector did not close its last session with 1000. Close codes: " + string.Join(",", server.Closes));
                    break;
                }

                case "enable_tcp_connection_failure_rate_sensor":
                    // (#1659 B2) period_ms. Used only by collector/windows/, which runs on Windows.
                    state.Collector.Windows.AddNetworkConnectionFailuresRate(TimeSpan.FromMilliseconds(int.Parse(step.Arg(0))));
                    break;

                default:
                    // The table connection verbs first: on a session collector they also serve the block verbs of
                    // the table fixture, with the scripted server in place of the recording sender.
                    if (await ExecuteTableConnectionStepAsync(state, step).ConfigureAwait(false))
                        break;

                    if (await ExecuteTableStepAsync(state, step).ConfigureAwait(false))
                        break;

                    if (await ExecuteLargeFileStepAsync(state, step).ConfigureAwait(false))
                        break;

                    throw new InvalidOperationException($"Unknown conformance action '{step.Action}'.");
            }
        }

        // A period whose first boundary (bars align to multiples of the period since 0001-01-01) lies in
        // the year 8214: within DateTime's range, and never reached by a case.
        private static readonly TimeSpan DiagnosticsNeverPost = TimeSpan.FromDays(3_000_000);

        // The scripted session server of a case, created by the first verb that needs it.
        private static ScriptedSessionServer SessionServer(ContractState state) =>
            state.SessionServer ?? (state.SessionServer = new ScriptedSessionServer());

        // A collector whose transport is the collector session to the scripted server: no
        // recording sender, everything it sends is a frame the server records. The pause between
        // attempts to open a session is shortened; no scenario depends on it.
        // The directives the collector receives are recorded into `directives`, whole and in order of
        // arrival: the managed collector handles them inside (no public surface), so the driver reads
        // its internal receiver, where the HTTP header path hands them too.
        private static DataCollector CreateCollectorOnSession(ScriptedSessionServer server, int maxValuesInPackage, int collectPeriodMs, int requestTimeoutMs,
            System.Collections.Concurrent.ConcurrentQueue<string> directives, Action<CollectorOptions> tune = null)
        {
            var options = new CollectorOptions
            {
                AccessKey = "conformance-key",
                ServerAddress = server.ServerAddress,
                Port = server.Port,
                AllowPlaintextTransport = true,
                Transport = CollectorTransport.Session,
                ClientName = "conformance-client",
                ComputerName = "conformance-host",
                Module = "conformance-module",
                MaxQueueSize = 20000,
                MaxValuesInPackage = maxValuesInPackage,
                PackageCollectPeriod = TimeSpan.FromMilliseconds(collectPeriodMs),
                RequestTimeout = TimeSpan.FromMilliseconds(requestTimeoutMs),
                ExceptionDeduplicatorWindow = TimeSpan.FromMilliseconds(100),
                MaxDeduplicatedMessages = 100,
                // As for the recording sender's collector: the table tick never runs on its own in a driver.
                ManualTableTick = true,
                SessionTimings = new HSMDataCollector.Client.Session.SessionTimings
                {
                    MinBackoff = TimeSpan.FromMilliseconds(50),
                    MaxBackoff = TimeSpan.FromMilliseconds(500),

                    // The long pauses of the table connection, shortened like the backoff so the cases are quick:
                    // how long a refused upgrade (404, 400) waits before it is asked again, and how long a block
                    // waits for a table connection before its tick gives up. Neither decides a case: a case waits
                    // for the state it needs (table_wait_connection_up before a tick that must send, after every
                    // lost connection and before a tick that follows a refusal), and a put that gave up waiting
                    // leaves its block at the head, with its sequence, for the next tick, which the case runs
                    // once the next connection is open. The end of a block's ack wait is the script's
                    // (ConfigureTableConnection), not this request timeout.
                    TableRefusedRetry = TimeSpan.FromMilliseconds(200),
                    TableConnectionWait = TimeSpan.FromMilliseconds(200),
                },
            };

            tune?.Invoke(options);

            var collector = new DataCollector(options);

            ((HSMDataCollector.Client.Session.SessionDataSender)options.DataSender).Directives.Observer = directives.Enqueue;

            return collector;
        }

        // The int values of the accepted list frames, read from the wire JSON of their elements.
        private static List<int> SessionDeliveredInts(ScriptedSessionServer server)
        {
            var values = new List<int>();

            foreach (var element in server.AcceptedElements("list"))
            {
                using (var document = JsonDocument.Parse(element))
                {
                    var root = document.RootElement;

                    if (root.TryGetProperty("Type", out var type) && type.ValueKind == JsonValueKind.Number && type.GetInt32() == 1
                        && root.TryGetProperty("Value", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
                        values.Add(number);
                }
            }

            return values;
        }

        // Re-checks until the condition holds or the timeout (seconds, as written in the fixture)
        // runs out; a timeout of 0 checks once.
        private static async Task<bool> PollAsync(Func<bool> condition, string timeoutSeconds)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(int.Parse(timeoutSeconds));

            while (!condition())
            {
                if (DateTime.UtcNow >= deadline)
                    return false;

                await Task.Delay(20).ConfigureAwait(false);
            }

            return true;
        }

        private static DataCollector CreateCollector(
            IDataSender sender,
            string computerName = "conformance-host",
            string module = "conformance-module",
            string accessKey = "conformance-key",
            string serverAddress = "https://localhost",
            int port = 443,
            int maxQueueSize = 20000,
            int maxValuesInPackage = 50,
            int collectPeriodMs = 20,
            int requestTimeoutMs = 1000)
        {
            return new DataCollector(new CollectorOptions
            {
                AccessKey = accessKey,
                ServerAddress = serverAddress,
                Port = port,
                ClientName = "conformance-client",
                ComputerName = computerName,
                Module = module,
                DataSender = sender,
                // Table cases drive the table tick themselves (table_tick); no tick runs on its own.
                ManualTableTick = true,
                MaxQueueSize = maxQueueSize,
                MaxValuesInPackage = maxValuesInPackage,
                PackageCollectPeriod = TimeSpan.FromMilliseconds(collectPeriodMs),
                RequestTimeout = TimeSpan.FromMilliseconds(requestTimeoutMs),
                ExceptionDeduplicatorWindow = TimeSpan.FromMilliseconds(100),
                MaxDeduplicatedMessages = 100,
            });
        }

        // The kinds of send a fixture names (expect_send_attempts, expect_sends).
        private static string ParseSendKind(string kind)
        {
            switch (kind)
            {
                case RecordingSender.ValueSend:
                case RecordingSender.RegistrationSend:
                    return kind;
                default:
                    throw new InvalidOperationException($"Unknown kind of send '{kind}': value or registration.");
            }
        }

        private static BarSensorOptions BuildConformanceBarOptions(int barPeriodMs, int postPeriodMs, int precision = 2)
        {
            // BarTickPeriod (and PostDataPeriod when post_period_ms = 0) are pinned a year out so the
            // only bar publishes a fixture can observe are the roll-on-add inside AddValue/AddPartial
            // and the partial-bar flush on Stop — no background CheckCurrentBar/send-loop ticks.
            var inert = TimeSpan.FromDays(365);

            return new BarSensorOptions
            {
                BarPeriod = TimeSpan.FromMilliseconds(barPeriodMs),
                PostDataPeriod = postPeriodMs <= 0 ? inert : TimeSpan.FromMilliseconds(postPeriodMs),
                BarTickPeriod = inert,
                Precision = precision,
            };
        }

        private static void CreateIntSensors(ContractState state, int count, string pathPrefix)
        {
            for (var i = 0; i < count; i++)
                AddSensor(state, state.IntSensors, state.Collector.CreateIntSensor(pathPrefix + "/" + i));
        }

        private static void CreateMixedInstantSensors(ContractState state, int count, string pathPrefix)
        {
            for (var i = 0; i < count; i++)
            {
                AddSensor(state, state.BoolSensors, state.Collector.CreateBoolSensor(pathPrefix + "/" + i + "/bool"));
                AddSensor(state, state.IntSensors, state.Collector.CreateIntSensor(pathPrefix + "/" + i + "/int"));
                AddSensor(state, state.DoubleSensors, state.Collector.CreateDoubleSensor(pathPrefix + "/" + i + "/double"));
                AddSensor(state, state.StringSensors, state.Collector.CreateStringSensor(pathPrefix + "/" + i + "/string"));
                AddSensor(state, state.EnumSensors, state.Collector.CreateEnumSensor(pathPrefix + "/" + i + "/enum"));
            }
        }

        // Same private-field seam the other collector tests use (PerformanceCounterIsolationTests & co.);
        // a rename fails here with a message instead of an opaque NullReferenceException.
        private static DataProcessor GetDataProcessor(DataCollector collector)
        {
            var field = typeof(DataCollector).GetField("_dataProcessor", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("DataCollector._dataProcessor not found (renamed?) — update the conformance driver's sampled-bar seam.");
            return (DataProcessor)field.GetValue(collector);
        }

        // create_sampled_double_bar_sensor (#1428): a CollectableBarMonitoringSensorBase — the base of
        // every managed default bar (UnixTotalCpu, WindowsSensorBase, …) — whose n-th sample is n.
        private sealed class ConformanceSampledBarSensor : CollectableBarMonitoringSensorBase<DoubleMonitoringBar, double>
        {
            private int _samples;

            internal ConformanceSampledBarSensor(BarSensorOptions options) : base(options) { }

            protected override double? GetBarData() => Interlocked.Increment(ref _samples);
        }

        /// <summary>
        /// A value sensor whose read always fails (#1426) — the managed twin of a native metric source
        /// answering HSM_METRIC_READ_SAMPLE_ERROR on every read.
        /// </summary>
        private sealed class ConformanceFailingSensor : MonitoringSensorBase<double, NoDisplayUnit>
        {
            private readonly string _message;

            internal ConformanceFailingSensor(MonitoringInstantSensorOptions options, string message) : base(options)
            {
                _message = message;
            }

            protected override double GetValue() => throw new IOException(_message);
        }

        /// <summary>
        /// Free space that falls linearly with elapsed time (#1426). A function of the CLOCK, not of the
        /// call count, so both drivers observe the same drain even though they read the disk a different
        /// number of times per post.
        /// </summary>
        private sealed class ScriptedDiskInfo : IDiskInfo
        {
            private readonly Stopwatch _elapsed = Stopwatch.StartNew();
            private readonly double _start;
            private readonly double _drainPerSecond;

            internal ScriptedDiskInfo(double start, double drainPerSecond)
            {
                _start = start;
                _drainPerSecond = drainPerSecond;
            }

            public long FreeSpace
            {
                get
                {
                    var remaining = _start - _drainPerSecond * _elapsed.Elapsed.TotalSeconds;

                    return remaining > 0.0 ? (long)remaining : 0L;
                }
            }

            public long FreeSpaceMb => FreeSpace / (1024L * 1024L);

            public string DiskLetter => "C";
        }

        private sealed class ConformanceDiskPredictionSensor : FreeDiskSpacePredictionBase
        {
            internal ConformanceDiskPredictionSensor(DiskSensorOptions options, IDiskInfo diskInfo)
                : base(options, diskInfo) { }
        }

        private static void AddSensor<T>(ContractState state, List<T> typedSensors, T sensor)
        {
            typedSensors.Add(sensor);
            state.Sensors.Add((IDisposable)sensor);
        }

        private static void AddIntSequence(
            ContractState state,
            int sensorCount,
            int valuesPerSensor,
            int startValue,
            SensorStatus status,
            string comment)
        {
            for (var sensorIndex = 0; sensorIndex < sensorCount; sensorIndex++)
            {
                for (var valueIndex = 0; valueIndex < valuesPerSensor; valueIndex++)
                {
                    var value = startValue + sensorIndex * valuesPerSensor + valueIndex;
                    state.IntSensors[sensorIndex].AddValue(value, status, comment);
                }
            }
        }

        private static Task AddIntParallelAsync(
            ContractState state,
            int workerCount,
            int valuesPerWorker,
            int sensorCount,
            SensorStatus status,
            string comment)
        {
            var tasks = Enumerable.Range(0, workerCount)
                .Select(worker => Task.Run(() =>
                {
                    for (var valueIndex = 0; valueIndex < valuesPerWorker; valueIndex++)
                    {
                        var sensorIndex = (worker + valueIndex) % sensorCount;
                        var value = worker * valuesPerWorker + valueIndex;
                        state.IntSensors[sensorIndex].AddValue(value, status, comment);
                    }
                }))
                .ToArray();

            return Task.WhenAll(tasks);
        }

        private static void AddMixedInstantSequence(
            ContractState state,
            int setCount,
            int valuesPerSet,
            int startValue,
            SensorStatus status,
            string comment)
        {
            for (var setIndex = 0; setIndex < setCount; setIndex++)
            {
                for (var valueIndex = 0; valueIndex < valuesPerSet; valueIndex++)
                {
                    var value = startValue + setIndex * valuesPerSet + valueIndex;
                    AddMixedInstantValue(state, setIndex, value, status, comment);
                }
            }
        }

        private static Task AddMixedInstantParallelAsync(
            ContractState state,
            int workerCount,
            int valuesPerWorker,
            int setCount,
            SensorStatus status,
            string comment)
        {
            var tasks = Enumerable.Range(0, workerCount)
                .Select(worker => Task.Run(() =>
                {
                    for (var valueIndex = 0; valueIndex < valuesPerWorker; valueIndex++)
                    {
                        var setIndex = (worker + valueIndex) % setCount;
                        var value = worker * valuesPerWorker + valueIndex;
                        AddMixedInstantValue(state, setIndex, value, status, comment);
                    }
                }))
                .ToArray();

            return Task.WhenAll(tasks);
        }

        private static Task ExpectConflictingMixedCreatesRejectedParallelAsync(
            ContractState state,
            int workerCount,
            int pathCount,
            string pathPrefix)
        {
            var tasks = Enumerable.Range(0, workerCount)
                .Select(worker => Task.Run(() =>
                {
                    for (var pathIndex = worker; pathIndex < pathCount; pathIndex += workerCount)
                    {
                        var path = pathPrefix + "/" + pathIndex.ToString(CultureInfo.InvariantCulture);

                        ExpectCreateRejected(() => state.Collector.CreateBoolSensor(path));
                        ExpectCreateRejected(() => state.Collector.CreateDoubleSensor(path));
                        ExpectCreateRejected(() => state.Collector.CreateStringSensor(path));
                        ExpectCreateRejected(() => state.Collector.CreateEnumSensor(path));
                    }
                }))
                .ToArray();

            return Task.WhenAll(tasks);
        }

        private static void ExpectCreateRejected<TSensor>(Func<TSensor> createSensor)
        {
            Assert.NotNull(Record.Exception(() => createSensor()));
        }

        private static void ExpectCollectorCreateRejected(string accessKey, string serverAddress, int port)
        {
            using (var sender = new RecordingSender())
            {
                DataCollector collector = null;
                var exception = Record.Exception(() =>
                {
                    collector = CreateCollector(sender, accessKey: accessKey, serverAddress: serverAddress, port: port);
                });

                collector?.Dispose();

                Assert.NotNull(exception);
            }
        }

        // expect_default_connection_address (#1593): pin the managed package default port — the
        // CollectorOptions.Port default (the DefaultPort const) — through the connection address a
        // port-less configuration produces. Everything except the port is configured, so the default
        // must flow into the address unchanged; a drifting DefaultPort turns the address red.
        // Endpoints is the same builder the HTTPS client consumes (InternalsVisibleTo seam); the
        // rendered address is compared as-is, mirroring the native driver's exact compare.
        private static void ExpectDefaultConnectionAddress(string expected)
        {
            var options = new CollectorOptions
            {
                AccessKey = "conformance-key",
                ServerAddress = "https://localhost",
            };

            Assert.Equal(expected, new HSMDataCollector.Client.Endpoints(options).ConnectionAddress);
        }

        private static void ExpectAddRejected(ContractState state, Action addValue)
        {
            var before = state.Sender.Values.Count;
            var exception = Record.Exception(addValue);

            Assert.Null(exception);
            Assert.Equal(before, state.Sender.Values.Count);
        }

        private static void DisposeSensor(ContractState state, int sensorIndex)
        {
            state.Sensors[sensorIndex]?.Dispose();
            state.Sensors[sensorIndex] = null;
        }

        private static void AddMixedInstantValue(ContractState state, int setIndex, int value, SensorStatus status, string comment)
        {
            state.BoolSensors[setIndex].AddValue(value % 2 == 0, status, comment);
            state.IntSensors[setIndex].AddValue(value, status, comment);
            state.DoubleSensors[setIndex].AddValue(value + 0.25, status, comment);
            state.StringSensors[setIndex].AddValue("value-" + value.ToString(CultureInfo.InvariantCulture), status, comment);
            state.EnumSensors[setIndex].AddValue(value % 4, status, comment);
        }

        private static async Task RepeatStartStopAddAsync(
            ContractState state,
            int cycles,
            int sensorIndex,
            SensorStatus status,
            string commentPrefix)
        {
            for (var cycle = 0; cycle < cycles; cycle++)
            {
                await state.Collector.Start().ConfigureAwait(false);
                state.IntSensors[sensorIndex].AddValue(cycle, status, commentPrefix + "-" + cycle);
                await state.Collector.Stop().ConfigureAwait(false);
            }
        }

        private static void AddBarIntSequence(ContractState state, int barIndex, int count, int startValue, int valueStep)
        {
            var sensor = state.IntBarSensors[barIndex];

            for (var i = 0; i < count; i++)
                sensor.AddValue(startValue + i * valueStep);
        }

        private static Task AddBarIntParallelAsync(ContractState state, int barIndex, int workerCount, int valuesPerWorker, int startValue)
        {
            var sensor = state.IntBarSensors[barIndex];

            var tasks = Enumerable.Range(0, workerCount)
                .Select(worker => Task.Run(() =>
                {
                    for (var valueIndex = 0; valueIndex < valuesPerWorker; valueIndex++)
                        sensor.AddValue(startValue + worker * valuesPerWorker + valueIndex);
                }))
                .ToArray();

            return Task.WhenAll(tasks);
        }

        private static BarSensorValueBase BarAt(ContractState state, int payloadIndex)
        {
            var values = state.Sender.Values;
            var resolved = payloadIndex < 0 ? values.Count + payloadIndex : payloadIndex;

            return Assert.IsAssignableFrom<BarSensorValueBase>(values[resolved]);
        }

        private static void ExpectBarField(ContractState state, int payloadIndex, string field, string expected)
        {
            var bar = BarAt(state, payloadIndex);

            switch (field)
            {
                case "type":
                    Assert.Equal(int.Parse(expected), (int)bar.Type);
                    return;
                case "status":
                    Assert.Equal(int.Parse(expected), (int)bar.Status);
                    return;
                case "count":
                    Assert.Equal(int.Parse(expected), bar.Count);
                    return;
            }

            if (field == "stddev")
                // CONFORMANCE-UNSUPPORTED: expect_bar_field stddev (#1529) — the managed collector does
                // not compute a bar StdDev (owner decision 2026-10-07 on #1509); only the native-only
                // fixture collector/native/bar_stddev_contract.hsmtest asserts it.
                throw new NotSupportedException("CONFORMANCE-UNSUPPORTED: expect_bar_field stddev (#1529)");

            var actual = GetBarNumericField(bar, field);
            var expectedValue = ParseDouble(expected);

            // Relative tolerance sidesteps formatting differences between language harnesses
            // (C# "R" round-trip vs C++ max-precision printing); type/count/status stay exact.
            var tolerance = Math.Max(1e-12, Math.Abs(expectedValue) * 1e-9);

            Assert.True(
                Math.Abs(actual - expectedValue) <= tolerance,
                $"Bar field '{field}': expected {expectedValue}, got {actual}.");
        }

        private static double GetBarNumericField(BarSensorValueBase bar, string field)
        {
            if (bar is BarSensorValueBase<int> intBar)
            {
                switch (field)
                {
                    case "min": return intBar.Min;
                    case "max": return intBar.Max;
                    case "mean": return intBar.Mean;
                    case "first": return intBar.FirstValue ?? double.NaN;
                    case "last": return intBar.LastValue;
                }
            }
            else if (bar is BarSensorValueBase<double> doubleBar)
            {
                switch (field)
                {
                    case "min": return doubleBar.Min;
                    case "max": return doubleBar.Max;
                    case "mean": return doubleBar.Mean;
                    case "first": return doubleBar.FirstValue ?? double.NaN;
                    case "last": return doubleBar.LastValue;
                }
            }

            throw new InvalidOperationException($"Unsupported bar field '{field}' for payload type '{bar.GetType().Name}'.");
        }

        private static long ToUnixMs(DateTime time) => (time.Ticks - 621355968000000000L) / 10000L;

        private static void ExpectBarAligned(BarSensorValueBase bar, long periodMs)
        {
            var openMs = ToUnixMs(bar.OpenTime);
            var closeMs = ToUnixMs(bar.CloseTime);

            Assert.Equal(periodMs, closeMs - openMs);
            Assert.Equal(0, openMs % periodMs);
        }

        private static void ExpectAllBarsAligned(ContractState state, long periodMs)
        {
            var bars = state.Sender.Values.OfType<BarSensorValueBase>().ToArray();

            Assert.NotEmpty(bars);

            foreach (var bar in bars)
                ExpectBarAligned(bar, periodMs);
        }

        private static void ExpectBarOpenTimesIncreasing(ContractState state)
        {
            var bars = state.Sender.Values.OfType<BarSensorValueBase>().ToArray();

            for (var i = 1; i < bars.Length; i++)
                Assert.True(
                    bars[i - 1].OpenTime < bars[i].OpenTime,
                    $"Bar open times must be strictly increasing, got {bars[i - 1].OpenTime:O} then {bars[i].OpenTime:O}.");
        }

        private static void ExpectBarOpenTimesNondecreasing(ContractState state)
        {
            var bars = state.Sender.Values.OfType<BarSensorValueBase>().ToArray();

            Assert.NotEmpty(bars);

            for (var i = 1; i < bars.Length; i++)
                Assert.True(
                    bars[i - 1].OpenTime <= bars[i].OpenTime,
                    $"Bar open times must never decrease, got {bars[i - 1].OpenTime:O} then {bars[i].OpenTime:O}.");
        }

        // Payloads sharing an OpenTime are snapshots of one bar: same CloseTime and First, Count never
        // shrinking in delivery order.
        private static void ExpectPartialBarsAccumulate(ContractState state)
        {
            var bars = state.Sender.Values.OfType<BarSensorValueBase>().ToArray();

            Assert.NotEmpty(bars);

            var latest = new Dictionary<DateTime, BarSensorValueBase>();
            foreach (var bar in bars)
            {
                if (latest.TryGetValue(bar.OpenTime, out var previous))
                {
                    Assert.Equal(previous.CloseTime, bar.CloseTime);
                    Assert.Equal(GetBarNumericField(previous, "first"), GetBarNumericField(bar, "first"));
                    Assert.True(previous.Count <= bar.Count, $"Partials of one bar must never lose Count, got {previous.Count} then {bar.Count}.");
                }

                latest[bar.OpenTime] = bar;
            }
        }

        private static async Task ExpectSentCountBetweenAsync(ContractState state, int min, int max, TimeSpan timeout)
        {
            Assert.True(
                await state.Sender.WaitForAtLeastAsync(min, timeout).ConfigureAwait(false),
                $"Expected at least {min} sent value(s), got {state.Sender.Values.Count}.");

            var count = state.Sender.Values.Count;

            Assert.True(count <= max, $"Expected at most {max} sent value(s), got {count}.");
        }

        private static void ExpectEachValueOnce(ContractState state, int startValue, int count)
        {
            var values = state.Sender.Values.OfType<IntSensorValue>().Select(value => value.Value).ToList();

            Assert.Equal(count, values.Count);

            var distinct = new HashSet<int>(values);

            Assert.Equal(count, distinct.Count);

            for (var value = startValue; value < startValue + count; value++)
                Assert.Contains(value, distinct);
        }

        private static async Task ExpectEventuallyPayloadContainsAsync(ContractState state, string substring, TimeSpan timeout)
        {
            var stopAt = DateTime.UtcNow + timeout;

            while (DateTime.UtcNow < stopAt)
            {
                if (state.Sender.Values.Any(value => PayloadText(value).Contains(substring)))
                    return;

                await Task.Delay(10).ConfigureAwait(false);
            }

            Assert.True(false, $"No payload contained '{substring}' within {timeout}.");
        }

        // Scans numeric payload values (rate/double/int) — used where the exact value is timing
        // dependent (rate = sum / measured elapsed) and the portable contract is only "the
        // accumulated sum eventually shows up as a positive rate".
        private static async Task ExpectEventuallyValueAboveAsync(ContractState state, double threshold, TimeSpan timeout)
        {
            var stopAt = DateTime.UtcNow + timeout;

            while (DateTime.UtcNow < stopAt)
            {
                if (state.Sender.Values.Any(value => TryGetNumericValue(value, out var numeric) && numeric > threshold))
                    return;

                await Task.Delay(10).ConfigureAwait(false);
            }

            Assert.True(false, $"No payload value above {threshold} within {timeout}.");
        }

        private static bool TryGetNumericValue(SensorValueBase value, out double numeric)
        {
            if (value is RateSensorValue rateValue)
            {
                numeric = rateValue.Value;
                return true;
            }

            if (value is DoubleSensorValue doubleValue)
            {
                numeric = doubleValue.Value;
                return true;
            }

            if (value is IntSensorValue intValue)
            {
                numeric = intValue.Value;
                return true;
            }

            numeric = 0;
            return false;
        }

        private static void ExpectPayloadValueSequence(ContractState state, int startPayloadIndex, int count, int startValue)
        {
            for (var offset = 0; offset < count; offset++)
            {
                var payload = PayloadText(state.Sender.Values[startPayloadIndex + offset]);
                Assert.Contains("\"Value\":" + (startValue + offset), payload);
            }
        }

        // Lifecycle-marker comments ("Start: dd/MM/yyyy HH:mm:ss" / "Stop: ...", #1433). Only the
        // layout is pinned — the instant is wall-clock and is never compared across implementations.
        // Every comment opening with "<prefix>: " must carry the shape, so a marker that loses its
        // format fails instead of silently dropping out of the count.
        private static void ExpectTimeMarkerComments(ContractState state, string prefix, int expected)
        {
            var head = prefix + ": ";
            var matched = 0;

            foreach (var comment in state.Sender.Values.Select(value => value.Comment ?? string.Empty))
            {
                if (!comment.StartsWith(head, StringComparison.Ordinal))
                    continue;

                Assert.True(
                    IsTimeMarkerComment(comment, head),
                    $"Marker comment is not '{prefix}: dd/MM/yyyy HH:mm:ss': {comment}");

                matched++;
            }

            Assert.True(matched == expected, $"Expected {expected} '{prefix}:' marker comment(s), got {matched}.");
        }

        private static bool IsTimeMarkerComment(string comment, string head)
        {
            const string layout = "dd/MM/yyyy HH:mm:ss";

            if (comment.Length != head.Length + layout.Length)
                return false;

            for (var i = 0; i < layout.Length; i++)
            {
                var actual = comment[head.Length + i];
                var digitExpected = layout[i] != '/' && layout[i] != ':' && layout[i] != ' ';

                if (digitExpected ? !char.IsDigit(actual) : actual != layout[i])
                    return false;
            }

            return true;
        }

        private static void ExpectPayloadTypeCounts(
            ContractState state,
            int boolCount,
            int intCount,
            int doubleCount,
            int stringCount,
            int enumCount)
        {
            var payloads = state.Sender.Values.Select(PayloadText).ToArray();

            Assert.Equal(boolCount, payloads.Count(payload => payload.Contains("\"Type\":0,")));
            Assert.Equal(intCount, payloads.Count(payload => payload.Contains("\"Type\":1,")));
            Assert.Equal(doubleCount, payloads.Count(payload => payload.Contains("\"Type\":2,")));
            Assert.Equal(stringCount, payloads.Count(payload => payload.Contains("\"Type\":3,")));
            Assert.Equal(enumCount, payloads.Count(payload => payload.Contains("\"Type\":10,")));
        }

        // The default-sensor catalog (#1099): build a built-in sensor's REAL registration request from
        // its managed prototype (Prototypes/Collections/**), the same source the production AddX path
        // uses. The AddAll* path passes null to Get; service status needs a non-null host-service
        // options object. Names mirror the native DefaultSensorIdFromName map. The queue-stat rows
        // compose their descriptions from the collector options (ApplyOptions), like production.
        private static AddOrUpdateSensorRequest BuildDefaultSensorRequest(string id, CollectorOptions collectorOptions, string interfaceName = null)
        {
            switch (id)
            {
                case "process_cpu": return new ProcessCpuPrototype().Get(null).ApiRequest;
                case "process_memory": return new ProcessMemoryPrototype().Get(null).ApiRequest;
                case "process_thread_count": return new ProcessThreadCountPrototype().Get(null).ApiRequest;
                case "process_threadpool_thread_count": return new ProcessThreadPoolThreadCountPrototype().Get(null).ApiRequest;
                case "total_cpu": return new TotalCPUPrototype().Get(null).ApiRequest;
                case "free_ram": return new FreeRamMemoryPrototype().Get(null).ApiRequest;
                case "free_disk_space": return new WindowsFreeSpaceOnDiskPrototype().Get(null).ApiRequest;
                case "free_disk_space_prediction": return new WindowsFreeSpaceOnDiskPredictionPrototype().Get(null).ApiRequest;
                // The Unix disk pair (#1414): same options as the Windows rows, but the sensor name
                // carries no drive letter (one root mount), which also changes the {name} the
                // free-space alert template interpolates. The prototypes construct without touching
                // the filesystem, so they build the same request on any CI OS.
                case "unix_free_disk_space": return new UnixFreeSpaceOnDiskPrototype().Get(null).ApiRequest;
                case "unix_free_disk_space_prediction": return new UnixFreeSpaceOnDiskPredictionPrototype().Get(null).ApiRequest;
                case "active_disk_time": return new WindowsActiveTimeDiskPrototype().Get(null).ApiRequest;
                case "disk_queue_length": return new WindowsDiskQueueLengthPrototype().Get(null).ApiRequest;
                case "disk_write_speed": return new WindowsDiskWriteSpeedPrototype().Get(null).ApiRequest;
                case "windows_last_restart": return new WindowsLastRestartPrototype().Get(null).ApiRequest;
                case "windows_install_date": return new WindowsInstallDatePrototype().Get(null).ApiRequest;
                case "windows_last_update": return new WindowsLastUpdatePrototype().Get(null).ApiRequest;
                case "windows_version": return new WindowsVersionPrototype().Get(null).ApiRequest;
                case "windows_app_error_logs": return new WindowsApplicationErrorLogsPrototype().Get(null).ApiRequest;
                case "windows_sys_error_logs": return new WindowsSystemErrorLogsPrototype().Get(null).ApiRequest;
                case "windows_app_warning_logs": return new WindowsApplicationWarningLogsPrototype().Get(null).ApiRequest;
                case "windows_sys_warning_logs": return new WindowsSystemWarningLogsPrototype().Get(null).ApiRequest;
                case "network_established": return new ConnectionsEstablishedCountPrototype().Get(null).ApiRequest;
                case "network_failures": return new ConnectionsFailuresCountPrototype().Get(null).ApiRequest;
                case "network_reset": return new ConnectionsResetCountPrototype().Get(null).ApiRequest;
                case "network_interface_received": return BuildNetworkInterfaceSpeedRequest(string.IsNullOrEmpty(interfaceName) ? "Ethernet" : interfaceName, received: true);
                case "network_interface_sent": return BuildNetworkInterfaceSpeedRequest(string.IsNullOrEmpty(interfaceName) ? "Ethernet" : interfaceName, received: false);
                case "collector_alive": return new ServiceAlivePrototype().Get(null).ApiRequest;
                case "collector_version": return new CollectorVersionPrototype().Get(null).ApiRequest;
                case "collector_errors": return new CollectorErrorsPrototype().Get(null).ApiRequest;
                case "product_version": return new ProductVersionPrototype().Get(null).ApiRequest;
                case "service_status": return new ServiceStatusPrototype().Get(new ServiceSensorOptions { IsHostService = true }).ApiRequest;
                case "queue_overflow": return new QueueOverflowPrototype().ApplyOptions(collectorOptions).Get(null).ApiRequest;
                case "queue_values_count": return new PackageValuesCountPrototype().ApplyOptions(collectorOptions).Get(null).ApiRequest;
                case "queue_process_time": return new PackageProcessTimePrototype().ApplyOptions(collectorOptions).Get(null).ApiRequest;
                case "queue_content_size": return new PackageContentSizePrototype().Get(null).ApiRequest;
                default: throw new ArgumentException("Unknown default sensor id name: " + id);
            }
        }

        private static CollectorOptions OptionsOf(DataCollector collector) =>
            (CollectorOptions)typeof(DataCollector)
                .GetField("_options", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(collector);

        // Build a registration request for the per-interface speed sensor catalog prototype (#1189).
        // The path mirrors the native RevealDefaultPath output (.computer/Network/<iface>/...) so the
        // suffix assertion in the conformance fixture matches both the managed and native drivers.
        private static AddOrUpdateSensorRequest BuildNetworkInterfaceSpeedRequest(string iface, bool received)
        {
            var direction = received ? "Received" : "Sent";
            var opts = new BarSensorOptions
            {
                Path = $".computer/Network/{iface}/{direction} MB,sec",
                IsComputerSensor = true,
                Type = HSMSensorDataObjects.SensorType.DoubleBarSensor,
                TTL = TimeSpan.FromMinutes(5),
                KeepHistory = TimeSpan.FromDays(90),
                SensorUnit = HSMSensorDataObjects.SensorRequests.Unit.MBytes_sec,
                Statistics = HSMSensorDataObjects.SensorRequests.StatisticsOptions.EMA,
                Alerts = new List<Alerts.BarAlertTemplate>(),
                EnableForGrafana = true,
                Description = $"Average {direction.ToLowerInvariant()} network speed on interface **{iface}**.",
            };
            return opts.ApiRequest;
        }

        // Canonical cross-language registration (AddOrUpdateSensorRequest) text — fixed field
        // order; the portable subset plus Alerts/TtlAlerts. TTLTicks are .NET ticks (ttl_ms * 10000).
        // Alerts are serialized through the real System.Text.Json (default encoder, numeric enums),
        // byte-identical to the native BuildAlertJson embedded in BuildRegistrationJson.
        private static string RegistrationText(AddOrUpdateSensorRequest request)
        {
            var ttls = request.TTLs == null
                ? "null"
                : "[" + string.Join(",", request.TTLs.Select(t => t?.ToString(CultureInfo.InvariantCulture) ?? "null")) + "]";

            var enums = request.EnumOptions == null
                ? "null"
                : "[" + string.Join(",", request.EnumOptions.Select(o =>
                    $"{{\"Key\":{o.Key},\"Value\":\"{EscapeJson(o.Value)}\",\"Color\":{o.Color},\"Description\":\"{EscapeJson(o.Description)}\"}}")) + "]";

            var alerts = request.Alerts == null ? "null" : JsonSerializer.Serialize(request.Alerts);
            var ttlAlerts = request.TtlAlerts == null ? "null" : JsonSerializer.Serialize(request.TtlAlerts);

            string Long(long? v) => v?.ToString(CultureInfo.InvariantCulture) ?? "null";
            string Int(int? v) => v?.ToString(CultureInfo.InvariantCulture) ?? "null";
            string Bool(bool? v) => v.HasValue ? (v.Value ? "true" : "false") : "null";

            return "{" +
                   "\"Command\":\"AddOrUpdate\"," +
                   $"\"Path\":\"{EscapeJson(request.Path)}\"," +
                   $"\"SensorType\":{(request.SensorType.HasValue ? ((int)request.SensorType.Value).ToString(CultureInfo.InvariantCulture) : "null")}," +
                   $"\"TTLTicks\":{ttls}," +
                   $"\"OriginalUnit\":{(request.OriginalUnit.HasValue ? ((int)request.OriginalUnit.Value).ToString(CultureInfo.InvariantCulture) : "null")}," +
                   $"\"Description\":{(request.Description == null ? "null" : "\"" + EscapeJson(request.Description) + "\"")}," +
                   $"\"EnumOptions\":{enums}," +
                   $"\"Alerts\":{alerts}," +
                   $"\"TtlAlerts\":{ttlAlerts}," +
                   $"\"KeepHistory\":{Long(request.KeepHistory)}," +
                   $"\"SelfDestroy\":{Long(request.SelfDestroy)}," +
                   $"\"Statistics\":{Int(request.Statistics.HasValue ? (int)request.Statistics.Value : (int?)null)}," +
                   $"\"DisplayUnit\":{Int(request.DisplayUnit)}," +
                   $"\"IsSingletonSensor\":{Bool(request.IsSingletonSensor)}," +
                   $"\"AggregateData\":{Bool(request.AggregateData)}," +
                   $"\"EnableGrafana\":{Bool(request.EnableGrafana)}," +
                   $"\"DefaultAlertsOptions\":{((long)request.DefaultAlertsOptions).ToString(CultureInfo.InvariantCulture)}" +
                   // Sensor move (#1724): present only when the sensor has previous paths, like the wire.
                   (request.PreviousPaths == null
                       ? ""
                       : ",\"PreviousPaths\":[" + string.Join(",", request.PreviousPaths.Select(p => "\"" + EscapeJson(p) + "\"")) + "]") +
                   "}";
        }

        // "key:value:color:description;key:value:color:description;..." — values must not
        // contain ':' or ';' (fixture authoring constraint).
        private static List<EnumOption> ParseEnumOptions(string text)
        {
            var options = new List<EnumOption>();

            foreach (var part in text.Split(';'))
            {
                var fields = part.Split(':');
                if (fields.Length != 4)
                    throw new InvalidOperationException($"Invalid enum option '{part}' — expected key:value:color:description.");

                options.Add(new EnumOption(
                    int.Parse(fields[0], CultureInfo.InvariantCulture),
                    fields[1],
                    fields[3],
                    int.Parse(fields[2], CultureInfo.InvariantCulture)));
            }

            return options;
        }

        /// <summary>
        /// Resolves a fixture payload index, where a NEGATIVE index counts back from the end
        /// (−1 = last), as the DSL spec documents and the native driver already implements. A
        /// fixture whose tail length depends on scheduler timing can only address the last payload.
        /// </summary>
        private static SensorValueBase PayloadAt(ContractState state, string index)
        {
            var values = state.Sender.Values;
            var position = int.Parse(index);

            if (position < 0)
                position += values.Count;

            Assert.InRange(position, 0, Math.Max(values.Count - 1, 0));

            return values[position];
        }

        // A registration index; a NEGATIVE index counts back from the end (-1 = last), like PayloadAt.
        // The canonical text of a log folder report (log_folder_contract.hsmtest), as the native driver writes it.
        // Declared kinds (#2118 part 5b) follow the folder, in their order; a report without kinds has no member.
        private static string LogFolderText(LogFolderRequest report) =>
            $"{{\"Command\":\"LogFolder\",\"Path\":\"{EscapeJson(report.Path)}\"," +
            $"\"ComputerName\":{(report.ComputerName == null ? "null" : $"\"{EscapeJson(report.ComputerName)}\"")}," +
            $"\"Module\":\"{EscapeJson(report.Module)}\",\"Folder\":\"{EscapeJson(report.Folder)}\"" +
            (report.Kinds == null ? string.Empty : ",\"Kinds\":[" + string.Join(",", report.Kinds.Select(LogKindText)) + "]") +
            "}";

        private static string LogKindText(LogKindDeclaration kind) =>
            $"{{\"Name\":{JsonTextOrNull(kind.Name)},\"Mask\":{JsonTextOrNull(kind.Mask)}," +
            $"\"StartPattern\":{JsonTextOrNull(kind.StartPattern)},\"Vrl\":{JsonTextOrNull(kind.Vrl)}}}";

        private static string JsonTextOrNull(string text) => text == null ? "null" : $"\"{EscapeJson(text)}\"";

        // The kinds of report_log_folder_with_kinds|folder[|name|mask|start_pattern|vrl]...: four text tokens per kind, none
        // for a call that declares no kind (an empty list).
        private static List<LogKindDeclaration> LogKindsFrom(ContractStep step)
        {
            Assert.True((step.ArgCount - 1) % 4 == 0, $"{step.Action} takes four args per kind (name|mask|start_pattern|vrl).");

            var kinds = new List<LogKindDeclaration>();
            for (var i = 1; i < step.ArgCount; i += 4)
                kinds.Add(new LogKindDeclaration
                {
                    Name = ExpandTextToken(step.Arg(i)),
                    Mask = ExpandTextToken(step.Arg(i + 1)),
                    StartPattern = ExpandTextToken(step.Arg(i + 2)),
                    Vrl = ExpandTextToken(step.Arg(i + 3)),
                });

            return kinds;
        }

        private static LogFolderRequest LogFolderReportAt(ContractState state, string index)
        {
            var reports = state.Sender.LogFolderReports;
            var position = int.Parse(index);

            if (position < 0)
                position += reports.Count;

            Assert.NotEmpty(reports);
            Assert.InRange(position, 0, reports.Count - 1);

            return reports[position];
        }

        private static AddOrUpdateSensorRequest RegistrationAt(ContractState state, string index)
        {
            var registrations = state.Sender.Registrations;
            var position = int.Parse(index);

            if (position < 0)
                position += registrations.Count;

            Assert.NotEmpty(registrations);
            Assert.InRange(position, 0, registrations.Count - 1);

            return registrations[position];
        }

        private static string PayloadText(SensorValueBase value)
        {
            if (value is BarSensorValueBase bar)
                return BarPayloadText(bar);

            if (value is FileSensorValue file)
                return FilePayloadText(file);

            return "{" +
                   $"\"Type\":{(int)value.Type}," +
                   $"\"Path\":\"{EscapeJson(value.Path)}\"," +
                   $"\"Value\":{PayloadValueText(value)}," +
                   $"\"Status\":{(int)value.Status}," +
                   $"\"Comment\":\"{EscapeJson(value.Comment)}\"" +
                   "}";
        }

        // Canonical cross-language bar payload text — field order and formatting are part of the
        // conformance contract (the C++ harness emits the same shape).
        private static string BarPayloadText(BarSensorValueBase bar)
        {
            string min, max, mean, first, last;

            if (bar is BarSensorValueBase<int> intBar)
            {
                min = intBar.Min.ToString(CultureInfo.InvariantCulture);
                max = intBar.Max.ToString(CultureInfo.InvariantCulture);
                mean = intBar.Mean.ToString(CultureInfo.InvariantCulture);
                first = intBar.FirstValue?.ToString(CultureInfo.InvariantCulture) ?? "null";
                last = intBar.LastValue.ToString(CultureInfo.InvariantCulture);
            }
            else if (bar is BarSensorValueBase<double> doubleBar)
            {
                min = CanonicalDoubleText(doubleBar.Min);
                max = CanonicalDoubleText(doubleBar.Max);
                mean = CanonicalDoubleText(doubleBar.Mean);
                first = doubleBar.FirstValue.HasValue ? CanonicalDoubleText(doubleBar.FirstValue.Value) : "null";
                last = CanonicalDoubleText(doubleBar.LastValue);
            }
            else
            {
                throw new InvalidOperationException($"Unsupported conformance bar payload type '{bar.GetType().FullName}'.");
            }

            return "{" +
                   $"\"Type\":{(int)bar.Type}," +
                   $"\"Path\":\"{EscapeJson(bar.Path)}\"," +
                   $"\"Min\":{min}," +
                   $"\"Max\":{max}," +
                   $"\"Mean\":{mean}," +
                   $"\"First\":{first}," +
                   $"\"Last\":{last}," +
                   $"\"Count\":{bar.Count}," +
                   $"\"OpenTimeMs\":{ToUnixMs(bar.OpenTime)}," +
                   $"\"CloseTimeMs\":{ToUnixMs(bar.CloseTime)}," +
                   $"\"Status\":{(int)bar.Status}," +
                   $"\"Comment\":\"{EscapeJson(bar.Comment)}\"" +
                   "}";
        }

        // Canonical cross-language file payload — content is asserted as UTF-8 text.
        private static string FilePayloadText(FileSensorValue file)
        {
            var content = file.Value == null ? string.Empty : Encoding.UTF8.GetString(file.Value.ToArray());

            return "{" +
                   $"\"Type\":{(int)file.Type}," +
                   $"\"Path\":\"{EscapeJson(file.Path)}\"," +
                   $"\"Value\":\"{EscapeJson(content)}\"," +
                   $"\"Name\":\"{EscapeJson(file.Name)}\"," +
                   $"\"Extension\":\"{EscapeJson(file.Extension)}\"," +
                   $"\"Status\":{(int)file.Status}," +
                   $"\"Comment\":\"{EscapeJson(file.Comment)}\"" +
                   "}";
        }

        private static string PayloadValueText(SensorValueBase value)
        {
            if (value is BoolSensorValue boolValue)
                return boolValue.Value ? "true" : "false";

            if (value is RateSensorValue rateValue)
                return CanonicalDoubleText(rateValue.Value);

            if (value is IntSensorValue intValue)
                return intValue.Value.ToString(CultureInfo.InvariantCulture);

            if (value is EnumSensorValue enumValue)
                return enumValue.Value.ToString(CultureInfo.InvariantCulture);

            if (value is DoubleSensorValue doubleValue)
                return CanonicalDoubleText(doubleValue.Value);

            if (value is StringSensorValue stringValue)
                return "\"" + EscapeJson(stringValue.Value) + "\"";

            // TimeSpan.ToString() is the "c" format; Version.ToString() drops trailing absent parts.
            if (value is TimeSpanSensorValue timeSpanValue)
                return "\"" + EscapeJson(timeSpanValue.Value.ToString()) + "\"";

            if (value is VersionSensorValue versionValue)
                return "\"" + EscapeJson(versionValue.Value.ToString()) + "\"";

            throw new InvalidOperationException($"Unsupported conformance payload type '{value.GetType().FullName}'.");
        }

        private static string EscapeJson(string value)
        {
            if (value == null)
                return null;

            var builder = new StringBuilder(value.Length);

            foreach (var ch in value)
            {
                switch (ch)
                {
                    case '\\':
                        builder.Append("\\\\");
                        break;
                    case '"':
                        builder.Append("\\\"");
                        break;
                    case '\b':
                        builder.Append("\\b");
                        break;
                    case '\f':
                        builder.Append("\\f");
                        break;
                    case '\n':
                        builder.Append("\\n");
                        break;
                    case '\r':
                        builder.Append("\\r");
                        break;
                    case '\t':
                        builder.Append("\\t");
                        break;
                    default:
                        if (ch < 0x20)
                            builder.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                        else
                            builder.Append(ch);
                        break;
                }
            }

            return builder.ToString();
        }

        // Canonical double text: the .NET Core 3.0+ shortest round-trip form, which is what
        // double.ToString("R") and System.Text.Json print on .NET 8 and what the native formatter
        // (double_format.hpp) writes. This driver runs on net48, whose "R" differs in two ways: it
        // falls back to 17 digits when 15 do not round-trip (0.3333333333333333 -> "0.33333333333333331")
        // and it switches to scientific notation from 1e15 ("1E+15"; .NET Core waits until 1e17). The
        // collector's own net472 wire (System.Text.Json "G17") cannot serve as the reference either:
        // it prints 0.1 as "0.10000000000000001". So the shortest digits are found here directly —
        // the first precision from 1 to 17 that parses back to the same double — and laid out with
        // the .NET Core rule: fixed for decimal exponents -4..16, otherwise d.dddE±XX (#1528).
        // Negative zero is written "0", as net48 and the native formatter do (.NET Core prints "-0";
        // number_format_contract excludes it). Caveat: net48's "E{p}" formatting and double.Parse
        // mis-round about 1% of arbitrary 16-17 digit doubles (measured against .NET 8 "R"), so this
        // is exact for the corpus values, which are all verified to round-trip on net48, not for any
        // computed double; a new 16-17 digit case must be checked on both drivers.
        private static string CanonicalDoubleText(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return value.ToString("R", CultureInfo.InvariantCulture);
            if (value == 0)
                return "0";

            string scientific = null;
            for (var precision = 1; precision <= 17; precision++)
            {
                scientific = value.ToString("E" + (precision - 1).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
                double parsed;
                try
                {
                    parsed = double.Parse(scientific, NumberStyles.Float, CultureInfo.InvariantCulture);
                }
                catch (OverflowException)
                {
                    continue; // net48 throws where .NET Core returns Infinity (DBL_MAX rounded up)
                }

                if (parsed == value)
                    break;
            }

            var negative = scientific[0] == '-';
            var marker = scientific.IndexOf('E');
            var exponent = int.Parse(scientific.Substring(marker + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            var mantissaStart = negative ? 1 : 0;
            var digits = scientific.Substring(mantissaStart, marker - mantissaStart).Replace(".", string.Empty).TrimEnd('0');

            var text = new StringBuilder();
            if (negative)
                text.Append('-');

            if (exponent >= -4 && exponent <= 16)
            {
                if (exponent < 0)
                    text.Append("0.").Append('0', -exponent - 1).Append(digits);
                else if (exponent + 1 >= digits.Length)
                    text.Append(digits).Append('0', exponent + 1 - digits.Length);
                else
                    text.Append(digits, 0, exponent + 1).Append('.').Append(digits, exponent + 1, digits.Length - exponent - 1);
            }
            else
            {
                text.Append(digits[0]);
                if (digits.Length > 1)
                    text.Append('.').Append(digits, 1, digits.Length - 1);
                text.Append('E').Append(exponent < 0 ? '-' : '+').Append(Math.Abs(exponent).ToString("00", CultureInfo.InvariantCulture));
            }

            return text.ToString();
        }

        private static double ParseDouble(string value)
        {
            if (string.Equals(value, "NaN", StringComparison.Ordinal))
                return double.NaN;
            if (string.Equals(value, "Infinity", StringComparison.Ordinal))
                return double.PositiveInfinity;
            if (string.Equals(value, "-Infinity", StringComparison.Ordinal))
                return double.NegativeInfinity;

            return double.Parse(value, CultureInfo.InvariantCulture);
        }

        private static SensorStatus ParseStatus(string value)
        {
            return (SensorStatus)Enum.Parse(typeof(SensorStatus), value);
        }

        // Tri-state nullable bool from the corpus: -1 => null, 0 => false, else true.
        private static bool? ParseTriBool(string value)
        {
            var v = int.Parse(value, CultureInfo.InvariantCulture);
            return v < 0 ? (bool?)null : v != 0;
        }

        private static SensorStatus ParseRawStatus(string value) => (SensorStatus)int.Parse(value, CultureInfo.InvariantCulture);

        private static string ExpandTextToken(string value)
        {
            const string repeatPrefix = "repeat:";

            if (!value.StartsWith(repeatPrefix, StringComparison.Ordinal))
            {
                if (string.Equals(value, "token:json-special", StringComparison.Ordinal))
                    return "quote\"slash\\tab\tnewline\n";
                if (string.Equals(value, "token:control-01", StringComparison.Ordinal))
                    return "a" + '\u0001' + "b";
                if (string.Equals(value, "token:control-02", StringComparison.Ordinal))
                    return "path" + '\u0002' + "part";
                if (string.Equals(value, "token:control-1f", StringComparison.Ordinal))
                    return "bad" + '\u001f' + "comment";
                if (string.Equals(value, "token:blank", StringComparison.Ordinal))
                    return " \t ";
                if (string.Equals(value, "token:null", StringComparison.Ordinal))
                    return null;

                return value;
            }

            var separator = value.IndexOf(':', repeatPrefix.Length);
            if (separator <= repeatPrefix.Length)
                throw new InvalidOperationException($"Invalid repeat token '{value}'.");

            var ch = value[repeatPrefix.Length];
            var count = int.Parse(value.Substring(separator + 1));

            return new string(ch, count);
        }

        private static IReadOnlyDictionary<string, IReadOnlyList<ContractStep>> ReadContractCases(string path)
        {
            var cases = new Dictionary<string, List<ContractStep>>(StringComparer.Ordinal);

            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith("#", StringComparison.Ordinal))
                    continue;

                var parts = line.Split('|');
                if (parts.Length < 2)
                    throw new InvalidOperationException($"Invalid conformance line: {line}");

                List<ContractStep> steps;
                if (!cases.TryGetValue(parts[0], out steps))
                {
                    steps = new List<ContractStep>();
                    cases.Add(parts[0], steps);
                }

                steps.Add(new ContractStep(parts[1], parts.Skip(2).ToArray()));
            }

            return cases.ToDictionary(x => x.Key, x => (IReadOnlyList<ContractStep>)x.Value, StringComparer.Ordinal);
        }

        // The shared fixtures, plus collector/windows/ on Windows: scenarios for sensors that exist
        // only there (the native driver registers that folder under if(WIN32)).
        private static IReadOnlyList<string> FindContractFiles()
        {
            var directory = FindContractDirectory();
            var files = Directory.GetFiles(directory, "*.hsmtest").ToList();
            var windowsOnly = Path.Combine(directory, "windows");

            if (DataCollector.IsWindowsOS && Directory.Exists(windowsOnly))
                files.AddRange(Directory.GetFiles(windowsOnly, "*.hsmtest"));

            return files.OrderBy(x => x, StringComparer.Ordinal).ToArray();
        }

        private static IReadOnlyList<string> FindMetaContractFiles() =>
            Directory.GetFiles(Path.Combine(FindContractDirectory(), "meta"), "*.hsmtest").OrderBy(x => x, StringComparer.Ordinal).ToArray();

        private static string FindContractDirectory()
        {
            var directory = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);

            while (directory != null)
            {
                var candidate = Path.Combine(directory.FullName, "tests", "conformance", "collector");
                if (Directory.Exists(candidate))
                    return candidate;

                directory = directory.Parent;
            }

            throw new DirectoryNotFoundException("Cannot find collector conformance contracts.");
        }

        public sealed class ContractStep
        {
            private readonly string[] _args;

            public ContractStep(string action, string[] args)
            {
                Action = action;
                _args = args;
            }

            public string Action { get; }

            public string Arg(int index) => _args[index];

            public int ArgCount => _args.Length;

            public bool TryArg(int index, out string value)
            {
                if (index < _args.Length)
                {
                    value = _args[index];
                    return true;
                }

                value = null;
                return false;
            }

            public override string ToString() => Action;
        }

        private sealed partial class ContractState
        {
            public DataCollector Collector { get; set; }

            public RecordingSender Sender { get; set; }

            // The scripted server of a session case; null in every other case.
            public ScriptedSessionServer SessionServer { get; set; }

            // The server directives the collector of a session case received, in order (#1660 step 5).
            public System.Collections.Concurrent.ConcurrentQueue<string> Directives { get; } = new System.Collections.Concurrent.ConcurrentQueue<string>();

            public List<IDisposable> Sensors { get; } = new List<IDisposable>();

            public List<IInstantValueSensor<int>> IntSensors { get; } = new List<IInstantValueSensor<int>>();

            public List<IInstantValueSensor<bool>> BoolSensors { get; } = new List<IInstantValueSensor<bool>>();

            public List<IInstantValueSensor<double>> DoubleSensors { get; } = new List<IInstantValueSensor<double>>();

            public List<IInstantValueSensor<string>> StringSensors { get; } = new List<IInstantValueSensor<string>>();

            public List<IInstantValueSensor<int>> EnumSensors { get; } = new List<IInstantValueSensor<int>>();

            public List<IInstantValueSensor<TimeSpan>> TimeSpanSensors { get; } = new List<IInstantValueSensor<TimeSpan>>();

            public List<IInstantValueSensor<Version>> VersionSensors { get; } = new List<IInstantValueSensor<Version>>();

            // Alert builder: alert_new starts CurrentAlert, the condition/action verbs mutate it,
            // alert_stage finalizes it into PendingAlerts, and the next create_*_with_alerts verb
            // consumes them as the sensor's options.Alerts/TtlAlerts.
            public AlertBuilder CurrentAlert { get; set; }

            public List<AlertBuilder> PendingAlerts { get; } = new List<AlertBuilder>();

            public List<IBarSensor<int>> IntBarSensors { get; } = new List<IBarSensor<int>>();

            public List<IBarSensor<double>> DoubleBarSensors { get; } = new List<IBarSensor<double>>();

            public List<IMonitoringRateSensor> RateSensors { get; } = new List<IMonitoringRateSensor>();

            public List<INoParamsFuncSensor<int>> FunctionSensors { get; } = new List<INoParamsFuncSensor<int>>();

            public List<IParamsFuncSensor<int, int>> ValuesFunctionSensors { get; } = new List<IParamsFuncSensor<int, int>>();

            public List<IFileSensor> FileSensors { get; } = new List<IFileSensor>();

            public List<IServiceCommandsSensor> ServiceCommandsSensors { get; } = new List<IServiceCommandsSensor>();
        }

        // Accumulates an alert from the corpus verbs (explicit property/operation/target — the
        // cross-language contract level; the C# DSL-sugar methods like IfValue are C#-only and
        // tested separately). Kind selects which AlertBaseTemplate subclass it becomes.
        private sealed class AlertBuilder
        {
            public string Kind = "instant";
            public List<AlertConditionTemplate> Conditions { get; } = new List<AlertConditionTemplate>();
            public AlertDestinationMode Destination { get; set; } = AlertDestinationMode.FromParent;
            public SensorStatus Status { get; set; } = SensorStatus.Ok;
            public string Template { get; set; }
            public string Icon { get; set; }
            public bool IsDisabled { get; set; }
            public long? ConfirmationTicks { get; set; }
            public TimeSpan? Inactivity { get; set; }

            public void AddCondition(AlertCombination combination, AlertProperty property, AlertOperation operation, TargetType targetType, string value)
            {
                Conditions.Add(AlertConditionTemplate.Build(
                    AlertTargetTemplate.Build(targetType, targetType == TargetType.LastValue ? null : value),
                    combination,
                    operation,
                    property));
            }
        }

        private static AlertBaseTemplate BuildAlertTemplate(AlertBuilder builder)
        {
            AlertBaseTemplate template;
            switch (builder.Kind)
            {
                case "bar":
                    template = new BarAlertTemplate();
                    break;
                case "ttl":
                    template = new SpecialAlertTemplate { TtlValue = builder.Inactivity };
                    break;
                default:
                    template = new InstantAlertTemplate();
                    break;
            }

            template.Conditions = builder.Conditions;
            template.DestinationMode = builder.Destination;
            template.Status = builder.Status;
            template.Template = builder.Template;
            template.Icon = builder.Icon;
            template.IsDisabled = builder.IsDisabled;
            template.ConfirmationPeriod = builder.ConfirmationTicks.HasValue ? TimeSpan.FromTicks(builder.ConfirmationTicks.Value) : (TimeSpan?)null;
            return template;
        }

        // Drain PendingAlerts into an InstantSensorOptions, partitioning by kind into the typed
        // Alerts (instant) and TtlAlerts (TTL) lists the converter expects.
        private static InstantSensorOptions BuildInstantOptionsWithAlerts(ContractState state, long ttlMs, int unit, string description)
        {
            var options = new InstantSensorOptions
            {
                TTL = ttlMs > 0 ? TimeSpan.FromMilliseconds(ttlMs) : (TimeSpan?)null,
                SensorUnit = unit >= 0 ? (Unit)unit : (Unit?)null,
                Description = description,
            };

            var instant = state.PendingAlerts.Where(a => a.Kind != "ttl").Select(a => (InstantAlertTemplate)BuildAlertTemplate(a)).ToList();
            var ttl = state.PendingAlerts.Where(a => a.Kind == "ttl").Select(a => (SpecialAlertTemplate)BuildAlertTemplate(a)).ToList();

            if (instant.Count > 0)
                options.Alerts = instant;

            if (ttl.Count > 0)
                options.TtlAlerts = ttl;

            state.PendingAlerts.Clear();
            return options;
        }

        // create_enum_sensor_full_options|path|ttl_ms|keep_history_ms|aggregate|grafana|is_computer|
        //     description|key:value:color:description;...  — drains PendingAlerts like
        // BuildInstantOptionsWithAlerts (instant/bar -> Alerts, ttl -> TtlAlerts).
        private static EnumSensorOptions BuildEnumFullOptions(ContractState state, ContractStep step)
        {
            var options = new EnumSensorOptions
            {
                TTL = long.Parse(step.Arg(1)) > 0 ? TimeSpan.FromMilliseconds(long.Parse(step.Arg(1))) : (TimeSpan?)null,
                KeepHistory = long.Parse(step.Arg(2)) > 0 ? TimeSpan.FromMilliseconds(long.Parse(step.Arg(2))) : (TimeSpan?)null,
                AggregateData = ParseTriBool(step.Arg(3)),
                EnableForGrafana = ParseTriBool(step.Arg(4)),
                IsComputerSensor = bool.Parse(step.Arg(5)),
                Description = ExpandTextToken(step.Arg(6)),
                EnumOptions = ParseEnumOptions(step.Arg(7)),
            };

            var instant = state.PendingAlerts.Where(a => a.Kind != "ttl").Select(a => (InstantAlertTemplate)BuildAlertTemplate(a)).ToList();
            var ttl = state.PendingAlerts.Where(a => a.Kind == "ttl").Select(a => (SpecialAlertTemplate)BuildAlertTemplate(a)).ToList();

            if (instant.Count > 0)
                options.Alerts = instant;

            if (ttl.Count > 0)
                options.TtlAlerts = ttl;

            state.PendingAlerts.Clear();
            return options;
        }

        private static Version ParseVersion(string major)
        {
            var parts = major.Split('.');
            switch (parts.Length)
            {
                case 2: return new Version(int.Parse(parts[0]), int.Parse(parts[1]));
                case 3: return new Version(int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]));
                default: return new Version(major);
            }
        }

        private sealed partial class RecordingSender : IDataSender
        {
            private readonly object _lock = new object();

            public IReadOnlyList<SensorValueBase> Values
            {
                get
                {
                    lock (_lock)
                        return _values.ToList();
                }
            }

            private readonly List<SensorValueBase> _values = new List<SensorValueBase>();

            private int _failNext;

            private int _hangSends;

            public void Dispose() { }

            // Each charged token makes one subsequent data-send attempt throw BEFORE anything is
            // recorded — the queue's re-enqueue/retry loop is what's under test. Priority sends do
            // not consume tokens. Failure must be an exception: the dispatch layer treats a default
            // PackageSendingInfo (Error == null) as success.
            public void FailNext(int count) => Interlocked.Add(ref _failNext, count);

            // Models a dead/black-holed transport: every data send blocks until the caller's
            // cancellation token fires (like the real HTTP client against an unreachable server).
            // Nothing is recorded — the bounded stop must give up on these sends, not wait them out.
            public void HangSends() => Volatile.Write(ref _hangSends, HangLatched);

            // (#1751) The same hang, but the cancellation of a send parked in it ends it: the sends
            // after it pass. A package cancelled in flight can then be seen to be sent again.
            public void HangSendsUntilCancelled() => Volatile.Write(ref _hangSends, HangUntilCancelled);

            private const int HangOff = 0;
            private const int HangLatched = 1;
            private const int HangUntilCancelled = 2;

            // (#1480) Lift the hang: every parked send continues (to the fail-token check below) and
            // later sends are not blocked. Mirrors the native hsm_collector_set_send_hang(false).
            public void ReleaseHangs()
            {
                Volatile.Write(ref _hangSends, HangOff);
                _hangRelease.TrySetResult(true);
            }

            // ---- (#1751) every send of every kind: the record of the sends, and set_sender_mode ----

            public const string ValueSend = "value";
            public const string RegistrationSend = "registration";

            private const int ModeUp = 0;
            private const int ModeDown = 1;
            private const int ModeHung = 2;

            // Guarded by _lock, with the record below: a send reads the mode it starts in and
            // enters the record in one step.
            private int _mode = ModeUp;

            // Completed when the mode leaves hung, with the mode that ended it; a new one for every
            // time it is entered.
            private TaskCompletionSource<int> _modeRelease =
                new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly List<string> _sends = new List<string>();

            // Every send the collector has started, by kind, in the order of their start: recorded
            // before anything can hang or fail it.
            public IReadOnlyList<string> Sends
            {
                get
                {
                    lock (_lock)
                        return _sends.ToList();
                }
            }

            // up: every send is accepted (a send parked in hung continues and is accepted). down:
            // every send fails at once, as a send with no answer does (a send parked in hung fails).
            // hung: every send waits until the collector gives it up (its token is cancelled).
            // A parked send ends with the mode that ended the hang, not with whatever mode is set
            // by the time its continuation runs (#1750): a case that sets down and then up fails
            // the parked send, whatever the thread pool does in between.
            public void SetMode(string mode)
            {
                int next;

                switch (mode)
                {
                    case "up": next = ModeUp; break;
                    case "down": next = ModeDown; break;
                    case "hung": next = ModeHung; break;
                    default: throw new InvalidOperationException($"set_sender_mode: unknown mode '{mode}' (up, down, hung).");
                }

                TaskCompletionSource<int> release = null;

                lock (_lock)
                {
                    if (_mode == ModeHung && next != ModeHung)
                    {
                        release = _modeRelease;
                        _modeRelease = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                    }

                    _mode = next;
                }

                release?.TrySetResult(next);
            }

            // The first step of every send: enters it in the record and applies the mode. Returns
            // false for a send the mode fails. A send without a wait completes synchronously, as
            // the sends of this sender always did.
            private async Task<bool> EnterAsync(string kind, CancellationToken token)
            {
                int mode;
                Task<int> release;

                lock (_lock)
                {
                    _sends.Add(kind);
                    mode = _mode;
                    release = _modeRelease.Task;
                }

                if (mode == ModeHung)
                {
                    Interlocked.Increment(ref _parkedSends);
                    try
                    {
                        var cancelled = Task.Delay(Timeout.Infinite, token);
                        if (await Task.WhenAny(release, cancelled).ConfigureAwait(false) != release)
                            await cancelled.ConfigureAwait(false);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _parkedSends);
                    }

                    mode = release.Result;
                }

                return mode != ModeDown;
            }

            // A send that got no answer: there is no status, so no queue takes it for a refusal.
            private static PackageSendingInfo NoAnswer() => new PackageSendingInfo(0, null, "Conformance: the sender is down.");

            // Data sends currently parked in the hang — their package has already left the queue.
            public int ParkedSends => Volatile.Read(ref _parkedSends);

            private readonly TaskCompletionSource<bool> _hangRelease =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            private int _parkedSends;

            public ValueTask<ConnectionResult> TestConnectionAsync() => new ValueTask<ConnectionResult>(ConnectionResult.Ok);

            public async ValueTask<PackageSendingInfo> SendDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token)
            {
                if (!await EnterAsync(ValueSend, token).ConfigureAwait(false))
                    return NoAnswer();

                var hang = Volatile.Read(ref _hangSends);

                if (hang != HangOff)
                {
                    Interlocked.Increment(ref _parkedSends);
                    try
                    {
                        // Parked until released or until the caller's cancellation fires (the stop
                        // path giving up on a dead transport), which throws as before.
                        var cancelled = Task.Delay(Timeout.Infinite, token);
                        if (await Task.WhenAny(_hangRelease.Task, cancelled).ConfigureAwait(false) != _hangRelease.Task)
                        {
                            // The hang that ends with its first cancellation ends here, before the
                            // cancellation reaches the collector: whatever the collector sends in
                            // answer to it passes.
                            if (hang == HangUntilCancelled)
                                Interlocked.CompareExchange(ref _hangSends, HangOff, HangUntilCancelled);

                            await cancelled.ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _parkedSends);
                    }
                }

                if (TryConsumeFailToken())
                    throw new InvalidOperationException("Conformance: injected send failure.");

                lock (_lock)
                    _values.AddRange(items);

                return default;
            }

            public async ValueTask<PackageSendingInfo> SendPriorityDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token)
            {
                if (!await EnterAsync(ValueSend, token).ConfigureAwait(false))
                    return NoAnswer();

                lock (_lock)
                    _values.AddRange(items);

                return default;
            }

            // Sensor registrations (AddOrUpdateSensorRequest) are part of the recorded contract
            // (registration_contract.hsmtest); they do not consume the fail/hang injection of the
            // data sends. set_sender_mode applies to them as to every send.
            public async ValueTask<PackageSendingInfo> SendCommandAsync(IEnumerable<CommandRequestBase> commands, CancellationToken token)
            {
                if (!await EnterAsync(RegistrationSend, token).ConfigureAwait(false))
                    return NoAnswer();

                lock (_lock)
                {
                    var list = commands.ToList();

                    foreach (var command in list)
                    {
                        if (command is AddOrUpdateSensorRequest registration)
                            _registrations.Add(registration);
                        else if (command is LogFolderRequest report)
                        {
                            // A log folder report always travels in a request of its own (#2118): an older server refuses
                            // the whole request, and the registrations in it would be lost.
                            if (list.Count != 1)
                                throw new InvalidOperationException($"A log folder report was sent with {list.Count - 1} other command(s).");

                            _logFolderReports.Add(report);
                        }
                    }
                }

                return default;
            }

            private readonly List<LogFolderRequest> _logFolderReports = new List<LogFolderRequest>();

            public IReadOnlyList<LogFolderRequest> LogFolderReports
            {
                get
                {
                    lock (_lock)
                        return _logFolderReports.ToList();
                }
            }

            // Zero timeout: checked once.
            public async Task<bool> WaitForLogFolderReportCountAsync(int count, TimeSpan timeout)
            {
                var stopAt = DateTime.UtcNow + timeout;

                while (DateTime.UtcNow < stopAt)
                {
                    if (LogFolderReports.Count == count)
                        return true;

                    await Task.Delay(10).ConfigureAwait(false);
                }

                return LogFolderReports.Count == count;
            }

            // Record a registration built outside the live send path (#1099 default-sensor catalog:
            // the prototype request, not a real platform sensor).
            public void RecordRegistration(AddOrUpdateSensorRequest registration)
            {
                lock (_lock)
                    _registrations.Add(registration);
            }

            public IReadOnlyList<AddOrUpdateSensorRequest> Registrations
            {
                get
                {
                    lock (_lock)
                        return _registrations.ToList();
                }
            }

            public async Task<bool> WaitForRegistrationCountAsync(int count, TimeSpan timeout)
            {
                var stopAt = DateTime.UtcNow + timeout;

                while (DateTime.UtcNow < stopAt)
                {
                    if (Registrations.Count == count)
                        return true;

                    await Task.Delay(10).ConfigureAwait(false);
                }

                return Registrations.Count == count;
            }

            private readonly List<AddOrUpdateSensorRequest> _registrations = new List<AddOrUpdateSensorRequest>();

            // File payloads are part of the recorded contract (file_contract.hsmtest); they do not
            // consume fail/hang injection — those fixtures target the data queue only.
            // set_sender_mode applies to them as to every send, and a file value is a value send.
            public async ValueTask<PackageSendingInfo> SendFileAsync(FileSensorValue file, CancellationToken token)
            {
                if (!await EnterAsync(ValueSend, token).ConfigureAwait(false))
                    return NoAnswer();

                lock (_lock)
                    _values.Add(file);

                return default;
            }

            public async Task<bool> WaitForCountAsync(int count, TimeSpan timeout)
            {
                var stopAt = DateTime.UtcNow + timeout;

                while (DateTime.UtcNow < stopAt)
                {
                    if (Values.Count == count)
                        return true;

                    await Task.Delay(10).ConfigureAwait(false);
                }

                return Values.Count == count;
            }

            public async Task<bool> WaitForAtLeastAsync(int count, TimeSpan timeout)
            {
                var stopAt = DateTime.UtcNow + timeout;

                while (DateTime.UtcNow < stopAt)
                {
                    if (Values.Count >= count)
                        return true;

                    await Task.Delay(10).ConfigureAwait(false);
                }

                return Values.Count >= count;
            }

            private bool TryConsumeFailToken()
            {
                while (true)
                {
                    var current = Volatile.Read(ref _failNext);

                    if (current <= 0)
                        return false;

                    if (Interlocked.CompareExchange(ref _failNext, current - 1, current) == current)
                        return true;
                }
            }
        }
    }
}
