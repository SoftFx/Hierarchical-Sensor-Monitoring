using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using HSMCommon.Model;
using HSMDatabase.AccessManager.DatabaseEntities;
using HSMServer.Core.Cache;
using HSMServer.Core.Cache.UpdateEntities;
using HSMServer.Core.Schedule;
using HSMServer.Core.TableOfChanges;
using NLog;


namespace HSMServer.Core.Model.Policies
{
    public abstract class SensorPolicyCollection : PolicyCollectionBase, IEnumerable<Policy>
    {

        // The data-policy twin of the journal call (#1588): every call site
        // of this class touches DATA policies, so the unified-journal kind is
        // fixed here while the base resolves the TTL kinds from the owning
        // collection.
        protected void CallDataJournal(Guid alertId, string oldValue, string newValue, InitiatorInfo initiator,
            bool isParentCall = false, bool stampOwnership = true) =>
            CallJournal(alertId, oldValue, newValue, initiator, isParentCall, stampOwnership,
                HSMServer.Core.Journal.JournalKinds.SensorDataPolicies);

        internal protected SensorResult SensorResult { get; protected set; } = SensorResult.Ok;

        internal protected PolicyResult PolicyResult { get; protected set; } = PolicyResult.Ok;

        internal protected PolicyResult NotificationResult { get; protected set; } = PolicyResult.Ok;

        internal protected PolicyResult ConfimationResult { get; protected set; } = PolicyResult.Ok;

        internal Action<ActionType, Policy> Uploaded;

        // Fires while the sensor holds its initialization lock (#1296), so subscribers must not
        // block. Reasoning: aicontext/features/server/overview.md, BaseSensorModel<T>.
        // The ExpiryEvaluation payload carries the evaluation context subscribers must reuse
        // instead of recomputing: the instant the decision was taken at (a schedule gate at a
        // fresh UtcNow can diverge across a minute/window boundary, #1404) and the value that
        // was judged (on the data path the event fires BEFORE the value reaches Storage, so
        // sensor.LastValue is still the previous value there).
        internal Action<BaseSensorModel, ExpiryEvaluation> SensorExpired;


        internal abstract void AddPolicy<U>(U policy) where U : Policy;

        internal abstract void AddDefault(DefaultAlertsOptions options);

        internal abstract Policy AddLargeFileAlert();

        internal abstract Policy AddServerDefaultAlert(string template);

        /// <summary>The journal record of a policy added before its sensor existed, written once the sensor is stored.</summary>
        internal void JournalAddedPolicy(Policy policy, InitiatorInfo initiator) =>
            CallDataJournal(policy.Id, string.Empty, policy.ToString(), initiator, stampOwnership: false);

        internal abstract void ApplyPolicies(List<string> policyIds, Dictionary<string, PolicyEntity> allPolicies);

        /// <summary>The message of the default alert of a File sensor created for large files (#1886).</summary>
        public const string LargeFileAlertTemplate = "[$product]$path new file $fileName ($fileSize) $link $fileNote";

        internal bool TryUpdate(List<PolicyUpdate> updates, InitiatorInfo initiator, out string error) =>
            TryUpdate(updates, initiator, out error, null);

        // #1401: the same update carrying a per-policy failure collector.
        // The aggregate `error` string cannot name the individual policies a
        // sensor refused or failed to re-evaluate, and the template-apply
        // path must tell the CALLER which alerts were not (re)created on
        // which sensor. The collector is passed PER CALL (a fresh list by
        // the apply path) — never shared mutable state; null callers (every
        // other update path) collect nothing, and the aggregate error
        // string keeps its exact shape. Since the #1563 review the entries
        // are typed: Rejected for a refused update, EvaluationError for a
        // policy that applied but whose revalidation threw.
        internal abstract bool TryUpdate(List<PolicyUpdate> updates, InitiatorInfo initiator, out string error,
            List<PolicyUpdateFailure> policyFailures);

        internal abstract void RemovePolicy(Guid policyId, InitiatorInfo initiator = null);


        internal void Reset()
        {
            SensorResult = SensorResult.Ok;
            PolicyResult = PolicyResult.Ok;
            NotificationResult = PolicyResult.Ok;
            ConfimationResult = PolicyResult.Ok;
        }

        public abstract IEnumerator<Policy> GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }


    public abstract class SensorPolicyCollection<T> : SensorPolicyCollection where T : BaseValue
    {
        private protected readonly Logger _logger = LogManager.GetLogger(nameof(SensorPolicyCollection));

        private protected CorrectTypePolicy<T> _typePolicy;
        private protected BaseSensorModel _sensor;

        protected readonly IAlertScheduleProvider _scheduleProvider;

        // #1563: error lines of the policies whose evaluator threw during the
        // last CalculateStorageResult pass. Consumed by TryUpdate after the
        // post-update revalidation, so a failed revalidation reports through
        // the same aggregate error string as a rejected policy update — while
        // the exception itself stays isolated (the caller's catch-all would
        // otherwise skip the DB write over an already-updated cache).
        private protected readonly List<string> _evaluationErrors = new();


        public SensorPolicyCollection(IAlertScheduleProvider provider)
        {
            _scheduleProvider = provider;
        }


        protected abstract bool CalculateStorageResult(T value, bool isLastValue, bool isRecalculate);


        internal override void Attach(BaseNodeModel sensor)
        {
            base.Attach(sensor);

            _sensor = (BaseSensorModel)_model;
            _sensor.Settings.TTL.SetIsSetOverride(() => TTLPolicies.Count > 0);

            _typePolicy = new CorrectTypePolicy<T>(_sensor);

            NotificationResult = new();
            PolicyResult = new();

            base.BuildDefault(sensor);
        }

        internal override void BuildDefault(BaseNodeModel node, PolicyEntity entity = null)
        {
            base.BuildDefault(node, entity);

            var firstTtl = node.Policies.TTLPolicies.FirstOrDefault();
            if (firstTtl != null)
                _typePolicy.Destination = firstTtl.Destination;
            _typePolicy.RebuildState();
        }


        internal bool TryValidate(BaseValue value, out T valueT, bool isLastValue = true) =>
            TryCheckValueType(value, out valueT) && CalculateStorageResult(valueT, isLastValue, false);

        // The #1563-review reset of _evaluationErrors lives in TryUpdate (before
        // the LastValue gate): TryRevalidate itself never reads the list, and
        // CalculateStorageResult clears it again at the top of every evaluation.
        internal bool TryRevalidate(BaseValue value) =>
            TryCheckValueType(value, out var valueT) && CalculateStorageResult(valueT, true, true);

        internal bool SensorTimeout(BaseValue value)
        {
            if (value is null || value.Status.IsOfftime())
                return false;

            var ttlSnapshot = TTLPolicies;

            foreach (var ttlPolicy in ttlSnapshot)
                RemoveAlert(ttlPolicy);

            var anyTimeout = false;

            // One evaluation instant for the whole pass (#1404): the per-policy
            // window decisions below and the transition raised at the end carry
            // the SAME timestamp, so a sweep straddling a minute boundary that
            // is also a window boundary cannot split the decision from its
            // notification. Evaluation time, not the value's timestamp: a stale
            // in-session last value passes the old gate even when "now" is
            // outside the session — the exact restart incident. Gating at
            // UtcNow also resolves the sensor on the first out-of-window
            // sweep (SetExpiredSnapshot fires on the TRANSITION), so a
            // session close without OffTime ends the alert instead of
            // leaving it firing into the night. The shared predicate with
            // the repeat-cancellation gate (#1405): one home for the
            // fail-open semantics.
            var evaluationTime = DateTime.UtcNow;

            foreach (var ttlPolicy in ttlSnapshot)
            {
                if (ttlPolicy is null || ttlPolicy.IsDisabled)
                    continue;

                if (ttlPolicy.IsOutsideSchedule(_scheduleProvider, evaluationTime))
                    continue;

                if (ttlPolicy.HasTimeout(value.LastUpdateTime))
                {
                    anyTimeout = true;
                    PolicyResult.AddAlert(ttlPolicy);
                    SensorResult += ttlPolicy.SensorResult;
                }
            }

            SensorExpired?.Invoke(_sensor, new ExpiryEvaluation(anyTimeout, evaluationTime, value));

            return anyTimeout;
        }

        private void RemoveAlert(Policy policy)
        {
            PolicyResult.RemoveAlert(policy);
            SensorResult -= policy.SensorResult;
        }

        private bool TryCheckValueType(BaseValue value, out T valueT)
        {
            valueT = value as T;

            if (!CorrectTypePolicy<T>.Validate(valueT))
            {
                SensorResult = _typePolicy.SensorResult;
                PolicyResult = _typePolicy.PolicyResult;
                NotificationResult = _typePolicy.PolicyResult;

                return false;
            }

            return true;
        }
    }


    public sealed class SensorPolicyCollection<ValueType, PolicyType> : SensorPolicyCollection<ValueType>
        where ValueType : BaseValue
        where PolicyType : Policy<ValueType>, new()
    {
        private readonly ConcurrentDictionary<Guid, PolicyType> _storage = new();


        public SensorPolicyCollection(IAlertScheduleProvider provider) : base(provider)
        {
        }

        protected override bool CalculateStorageResult(ValueType value, bool isLastValue, bool isReplace)
        {
            SensorResult = SensorResult.Ok;
            PolicyResult = new();
            NotificationResult = new();
            ConfimationResult = new();
            _evaluationErrors.Clear();

            if (!value.Status.IsOfftime() && _sensor.State != SensorState.Muted)
            {
                foreach (var policy in _storage.Values)
                {
                    if (policy.IsDisabled)
                        continue;

                    // #1563: per-policy isolation. An evaluator exception (e.g.
                    // the Length executor on a stored null string) used to
                    // escape the whole pass: on the post-update revalidation
                    // path the in-memory policy updates had already happened,
                    // so the caller's catch-all skipped the DB write and left
                    // memory and storage diverged. A broken policy is now
                    // marked, logged, and skipped for this pass — the siblings
                    // below still evaluate, and no value/update is rejected
                    // over a policy it cannot control.
                    try
                    {
                        bool schedulePassed = true;
                        if (policy.ScheduleId.HasValue)
                        {
                            if (value is BarBaseValue barValue)
                                schedulePassed = _scheduleProvider.IsWorkingTime(policy.ScheduleId.Value, barValue.OpenTime, barValue.CloseTime);
                            else
                                schedulePassed = _scheduleProvider.IsWorkingTime(policy.ScheduleId.Value, value.LastUpdateTime);
                        }

                        if (!schedulePassed)
                            continue;

                        if (policy.Validate(value))
                        {
                            PolicyResult.AddAlert(policy);

                            if (isLastValue)
                                SensorResult += policy.SensorResult;

                            if (isReplace)
                                NotificationResult.AddSingleAlert(policy);
                            else
                                NotificationResult.AddAlert(policy);
                        }
                        else
                        {
                            if (policy.ConfirmationPeriod is not null)
                                ConfimationResult.AddAlert(policy);
                        }
                    }
                    catch (Exception ex)
                    {
                        // #1563 review: the message split. The raw ex.Message
                        // ("Object reference not set to an instance of an
                        // object.") is operator context — it stays in the log
                        // warn below, with the exception attached. Every
                        // user-facing consumer of this failure (the sensor's
                        // Error status via SetEvaluationError, the aggregate
                        // update error, the template warning, the journal
                        // record) gets a text a user can act on instead: the
                        // alert named by its RULE (Condition + actions, the
                        // same rendering the journal uses for policy edits),
                        // not by a GUID plus a runtime detail.
                        var message = $"Alert '{policy}' could not be evaluated for the current value";

                        // Warn on the TRANSITION into the failure only
                        // (HasEvaluationError): the marking below repeats on
                        // every pass, and a hot sensor would flood the log.
                        if (!policy.HasEvaluationError)
                            _logger.Warn(ex, $"Failed to evaluate alert {policy.Id} on sensor {_sensor?.Id}: {ex.Message}");

                        policy.SetEvaluationError(message);
                        _evaluationErrors.Add(message);

                        if (isLastValue)
                            SensorResult += policy.SensorResult;
                    }
                }
            }

            SensorTimeout(value);

            return true;
        }

        internal override void AddPolicy<T>(T policy)
        {
            if (policy is PolicyType typedPolicy)
            {
                _storage.TryAdd(policy.Id, typedPolicy);
            }
        }

        internal override void RemovePolicy(Guid policyId, InitiatorInfo initiator = null)
        {
            if (_storage.TryRemove(policyId, out var oldPolicy))
            {
                Uploaded?.Invoke(ActionType.Delete, oldPolicy);

                if (initiator is not null)
                    CallDataJournal(policyId, oldPolicy.ToString(), string.Empty, initiator);
            }
        }

        internal override bool TryUpdate(List<PolicyUpdate> updatesList, InitiatorInfo initiator, out string error,
            List<PolicyUpdateFailure> policyFailures)
        {
            var updates = updatesList.Where(u => u.Id != Guid.Empty).ToDictionary(u => u.Id);
            var errors = new StringBuilder(1 << 5);

            if (initiator is { IsTemplateApply: true })
            {
                foreach (var update in updatesList)
                {
                    // #1077: PreservesOperatorToggle rides on updates the
                    // apply built for a policy a user has toggled — the
                    // template owns the content, the operator owns the
                    // disable toggle, so the re-apply goes through instead of
                    // freezing the policy at its pre-toggle content. Only a
                    // USER owner marks an operator's toggle: a template
                    // apply reclaims its own policy from any other
                    // higher-priority owner instead of skipping it forever.
                    var changeInfo = AlertChangeTable[update.Id.ToString()];

                    if (changeInfo.CanChange(initiator) || update.PreservesOperatorToggle ||
                        changeInfo.Initiator.Type != InitiatorType.User)
                    {
                        if (_storage.TryGetValue(update.Id, out var existingPolicy))
                        {
                            // UPDATE existing template-created policy in-place
                            var oldPolicy = existingPolicy.ToString();
                            if (existingPolicy.TryUpdate(update, out var err))
                            {
                                CallDataJournal(update.Id, oldPolicy, existingPolicy.ToString(), initiator,
                                    stampOwnership: !update.PreserveChangeOwnership);
                                Uploaded?.Invoke(ActionType.Update, existingPolicy);
                            }
                            else
                            {
                                errors.AppendLine(err);
                                policyFailures?.Add(new PolicyUpdateFailure(PolicyUpdateFailureKind.Rejected, err));
                            }
                        }
                        else
                        {
                            // ADD new template-created policy
                            var policy = new PolicyType();

                            if (policy.TryUpdate(update, out var err, _sensor))
                            {
                                AddPolicy(policy);

                                CallDataJournal(policy.Id, string.Empty, policy.ToString(), initiator);
                                Uploaded?.Invoke(ActionType.Add, policy);
                            }
                            else
                            {
                                // The rejected policy is never created — not in
                                // memory, not in the DB — while the template
                                // save reports success. The collector (#1401)
                                // names it for the caller's warnings channel.
                                errors.AppendLine(err);
                                policyFailures?.Add(new PolicyUpdateFailure(PolicyUpdateFailureKind.Rejected, err));
                            }
                        }
                    }
                }
            }
            else
            {
                foreach (var (id, policy) in _storage)
                    if (AlertChangeTable[id.ToString()].CanChange(initiator))
                    {
                        if (updates.TryGetValue(id, out var update))
                        {
                            if (policy.TemplateId != null && !initiator.IsForceUpdate && !initiator.IsTemplateApply)
                            {
                                if (policy.IsDisabled != update.IsDisabled)
                                {
                                    var oldPolicy = policy.ToString();
                                    policy.SetDisabled(update.IsDisabled);
                                    CallDataJournal(id, oldPolicy, policy.ToString(), initiator);
                                    Uploaded?.Invoke(ActionType.Update, policy);
                                }
                            }
                            else
                            {
                                var oldPolicy = policy.ToString();

                                if (policy.TryUpdate(update, out var err))
                                {
                                    // #1409/#1451: an update carrying
                                    // PreserveChangeOwnership (schedule
                                    // detach, folder chat removal) is system
                                    // housekeeping, not a user's policy edit —
                                    // the journal record for the content
                                    // change still fires, but the change-table
                                    // owner must not be re-stamped down to the
                                    // system initiator. Every other update
                                    // stamps unconditionally, as before.
                                    CallDataJournal(id, oldPolicy, policy.ToString(), initiator,
                                        stampOwnership: !update.PreserveChangeOwnership);
                                    Uploaded?.Invoke(ActionType.Update, policy);
                                }
                                else
                                    errors.AppendLine(err);
                            }
                        }
                        else
                        {
                            if (policy.TemplateId != null && !initiator.IsForceUpdate && !initiator.IsTemplateApply)
                                continue;

                            // A collector's list reconciles the collector's own alerts, never a default alert the server added.
                            if (initiator.Type == InitiatorType.DataCollector && !initiator.IsForceUpdate && IsUntouchedServerDefaultAlert(id))
                                continue;

                            RemovePolicy(id, initiator);
                        }
                    }

                var prioritySensorsExist = _storage.Any(u => !AlertChangeTable[u.Key.ToString()].CanChange(initiator));

                if (!prioritySensorsExist)
                {
                    foreach (var update in updatesList)
                        // Treat demote-from-TTL rows like new policies: their non-empty Id is
                        // absent from regular storage but must be preserved across the toggle. See #1207.
                        // Template-owned TTL alerts are blocked here — the regular update path also
                        // restricts template policies to IsDisabled toggles, and PolicyCollectionBase.
                        // UpdateTTLs preserves TTL entries with TemplateId, so blocking the add
                        // leaves the TTL intact (demote effectively denied). Mirrors lines 294/319.
                        if ((update.Id == Guid.Empty || !_storage.ContainsKey(update.Id))
                            && (update.TemplateId == null || initiator.IsForceUpdate || initiator.IsTemplateApply))
                        {
                            var policy = new PolicyType();

                            if (policy.TryUpdate(update, out var err, _sensor))
                            {
                                AddPolicy(policy);

                                CallDataJournal(policy.Id, string.Empty, policy.ToString(), initiator);
                                Uploaded?.Invoke(ActionType.Add, policy);
                            }
                            else
                                errors.AppendLine(err);
                        }
                }
            }

            // #1563 review: reset BEFORE the LastValue gate — a sensor with no
            // last value skips TryRevalidate (and CalculateStorageResult's own
            // reset), and stale lines from an earlier ingestion pass must not
            // leak into this update's aggregate error, naming policies this
            // update may have just removed.
            _evaluationErrors.Clear();

            if (_sensor?.LastValue is ValueType valueT)
                TryRevalidate(valueT);

            // #1563: a policy that failed the post-update revalidation reports
            // through the same aggregate error as a rejected update above, and
            // rides the caller's collector as an EvaluationError — the policy
            // APPLIED and persisted, so the template path must not report it
            // as "not applied". The update itself (and the caller's DB write)
            // is NOT rolled back: the revalidation verdict is advisory
            // marking, and aborting here would again diverge memory from
            // storage.
            foreach (var evaluationError in _evaluationErrors)
            {
                errors.AppendLine(evaluationError);
                policyFailures?.Add(new PolicyUpdateFailure(PolicyUpdateFailureKind.EvaluationError, evaluationError));
            }

            error = errors.Length > 0 ? errors.ToString() : null;

            return string.IsNullOrEmpty(error);
        }

        internal override void ApplyPolicies(List<string> policyIds, Dictionary<string, PolicyEntity> allPolicies)
        {
            foreach (var id in policyIds ?? Enumerable.Empty<string>())
                if (allPolicies.TryGetValue(id, out var entity))
                {
                    var policy = new PolicyType();

                    policy.Apply(entity, _sensor);

                    _storage.TryAdd(policy.Id, policy);
                }
        }

        internal override void AddDefault(DefaultAlertsOptions options)
        {
            var policy = new PolicyType();

            var statusUpdate = new PolicyUpdate
            {
                Id = Guid.NewGuid(),
                Status = SensorStatus.Ok,
                Template = $"$prevStatus->$status [$product]$path = $comment",
                Destination = new(),
                Conditions =
                [
                    new PolicyConditionUpdate(
                        PolicyOperation.IsChanged,
                        PolicyProperty.Status,
                        new TargetValue(TargetType.LastValue, _sensor.Id.ToString())),
                ],
                IsDisabled = options.HasFlag(DefaultAlertsOptions.DisableStatusChange)
            };

            if (policy.TryUpdate(statusUpdate, out _, _sensor))
            {
                AddPolicy(policy);
                Uploaded?.Invoke(ActionType.Add, policy);
            }
        }

        // The default alert of a File sensor created for large files (#1886): "new data has been received", sent where
        // the product's other alerts go, with the file's name, size and page. A policy like any other: persisted through
        // Uploaded, and journaled by the caller once the sensor is stored (JournalAddedPolicy); the user may change or
        // remove it, and nothing adds it again. It is the server's, not the collector's: the alert list a registration
        // carries (the creating one too) reconciles the collector's own alerts, so it neither removes this one nor is
        // blocked by it (see TryUpdate). A forced registration still may.
        internal override Policy AddLargeFileAlert()
        {
            var policy = new PolicyType();

            var update = new PolicyUpdate
            {
                Id = Guid.NewGuid(),
                Status = SensorStatus.Ok,
                Template = LargeFileAlertTemplate,
                Destination = new PolicyDestinationUpdate(PolicyDestinationMode.FromParent),
                Conditions =
                [
                    new PolicyConditionUpdate(
                        PolicyOperation.ReceivedNewValue,
                        PolicyProperty.NewSensorData,
                        new TargetValue(TargetType.LastValue, _sensor.Id.ToString())),
                ],
            };

            if (!policy.TryUpdate(update, out _, _sensor))
                return null;

            AddPolicy(policy);

            AlertChangeTable[policy.Id.ToString()].SetUpdate(LargeFileAlertOwner);
            Uploaded?.Invoke(ActionType.Add, policy);

            return policy;
        }

        // The default alert of a sensor the server posts itself (#2041): "status changed to Error" with the server's
        // template, sent where the product's other alerts go. Added at the sensor's creation only, persisted through
        // Uploaded and journaled by the caller once the sensor is stored, like the default alert of large files; the user
        // may change or remove it, and nothing adds it again.
        internal override Policy AddServerDefaultAlert(string template)
        {
            var policy = new PolicyType();

            var update = new PolicyUpdate
            {
                Id = Guid.NewGuid(),
                Status = SensorStatus.Ok,
                Template = template,
                Destination = new PolicyDestinationUpdate(PolicyDestinationMode.FromParent),
                Conditions =
                [
                    new PolicyConditionUpdate(
                        PolicyOperation.IsChangedToError,
                        PolicyProperty.Status,
                        new TargetValue(TargetType.LastValue, _sensor.Id.ToString())),
                ],
            };

            if (!policy.TryUpdate(update, out _, _sensor))
                return null;

            AddPolicy(policy);

            AlertChangeTable[policy.Id.ToString()].SetUpdate(ServerDefaultAlertOwner);
            Uploaded?.Invoke(ActionType.Add, policy);

            return policy;
        }

        internal const string ServerDefaultAlertOwnerInfo = "default alert of the server";

        internal static InitiatorInfo ServerDefaultAlertOwner { get; } = InitiatorInfo.AsSystemInfo(ServerDefaultAlertOwnerInfo);

        internal const string LargeFileAlertOwnerInfo = "default alert of large files";

        /// <summary>
        /// The change-table owner of the default alert of large files: the system, marked. Any edit stamps another owner (a
        /// user, a template), and from then on the alert is treated as that owner's.
        /// </summary>
        internal static InitiatorInfo LargeFileAlertOwner { get; } = InitiatorInfo.AsSystemInfo(LargeFileAlertOwnerInfo);

        // A default alert the server added (of large files, or of a server-posted sensor), untouched since.
        private bool IsUntouchedServerDefaultAlert(Guid policyId) =>
            AlertChangeTable[policyId.ToString()].Initiator is { Type: InitiatorType.System, Info: LargeFileAlertOwnerInfo or ServerDefaultAlertOwnerInfo };

        public override IEnumerator<Policy> GetEnumerator() => _storage.Values.GetEnumerator();
    }
}