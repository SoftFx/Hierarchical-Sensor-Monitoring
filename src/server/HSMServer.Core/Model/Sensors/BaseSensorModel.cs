using HSMCommon.Model;
using HSMDatabase.AccessManager.DatabaseEntities;
using HSMServer.Core.Cache.UpdateEntities;
using HSMServer.Core.DataLayer;
using HSMServer.Core.Model.NodeSettings;
using HSMServer.Core.Model.Policies;
using HSMServer.Core.TableOfChanges;
using HSMServer.Core.Model.Requests;
using HSMServer.Core.Model.Sensors;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HSMServer.Core.Model
{

    public interface IBarSensor
    {
        BarBaseValue LocalLastValue { get; }
    }


    // Outcome of a bounded history-load retry (#1344). The sweep charges its per-sweep budget
    // on Failed alone: Suppressed did no database work, and Loaded is an ordinary read pair
    // that must not throttle recovery.
    internal enum HistoryLoadRetryResult
    {
        Suppressed,
        Failed,
        Loaded,
    }


    public abstract class BaseSensorModel : BaseNodeModel
    {
        private static readonly SensorResult _muteResult = new(SensorStatus.OffTime, "Muted");

        public override SensorSettingsCollection Settings { get; } = new();

        public override SensorPolicyCollection Policies { get; }

        public DateTime From => Storage.From;

        public DateTime To => Storage.To;

        protected abstract ValuesStorage Storage { get; }

        internal bool IsExpired { get; set; }

        // #1441 diagnostics (Architecture Rule #8 — no silent data loss):
        // unusual ingest shapes are counted per sensor so the loss shapes
        // TAM-1870 hid are visible. Fields (not properties) because they are
        // updated with Interlocked. Written from the owning product's queue
        // thread (and the UI value-edit thread); read by tests and logs.
        internal long OutOfOrderValuesStored;
        internal long SameTickValuesSuperseded;
        internal long RejectedValues;
        // Values refused because their type is another than the sensor's (#1991): a sender that
        // got a sensor's type wrong sends it wrong on every cycle, so unlike the singleton
        // rejections these are logged too (Warn, first occurrence and then every 1000th).
        internal long WrongTypeValuesRefused;
        // Out-of-order values NOT persisted because their tick lands on or
        // inside an existing AGGREGATED span row (#1441 round-7): with
        // AggregateValues on, one row stands for a whole run of equal values
        // (DB key = the span's first tick, LastUpdateTime = the last one), so
        // a direct write there would replace the stored run with a count-1
        // value (pre-#1441 the re-send was dropped and the row survived) or
        // add a row overlapping the span. Skipped and counted instead —
        // the probe runs only on this cold path (aggregate sensors'
        // out-of-order writes), never on the regular ingest hot path.
        internal long AggregateSpanOverlapsSkipped;
        // Out-of-order values NOT persisted because their timestamp precedes the
        // sensor's history floor (the KeepHistory window, when configured, and
        // the last history clear — explicit or automatic retention pass, see
        // HistoryClearedTo): without a floor, a skewed or hostile
        // clock could force one weekly LevelDB per distinct past week and
        // re-fill windows the operator cleared. Deliberately NOT Storage.From:
        // the history load seeds it with the oldest stored row, which would make
        // legitimate backfill lossy depending on restart history.
        // The floor is bounded ONLY by KeepHistory and explicit clears: with
        // Forever retention (KeepHistory = None, never cleared) it is
        // DateTime.MinValue, so such sensors accept arbitrary past timestamps
        // and the weekly-database protection does NOT apply to them. The same
        // MinValue applies to KeepHistory inherited from a folder when the
        // folder window never expires for the retention pass (FromFolder with
        // Ticks = 0 and no FolderPreset: a calendar preset stored by a build
        // before #1864 and not yet resolved at start) or is too large to shift
        // (FromFolder Forever, long.MaxValue) — the floor mirrors TimeIsUp,
        // not just IsNone.
        internal long OutOfRetentionValues;

        // Upper bound of the last history clear (ClearSensorHistory), null =
        // never cleared in this process. Both clear paths stamp it — explicit
        // operator clears AND the automatic KeepHistory retention pass, which
        // routes through the same method (monotone max, #1441 round-4): a
        // later, wider pass must never lower a floor an earlier clear raised.
        // Consequence, kept deliberately (round-6/round-7 adjudication):
        // widening KeepHistory does NOT lower this floor until restart, so
        // backfill into the newly opened older window is conservatively
        // refused (counted as OutOfRetentionValues) for the current uptime.
        // The floor half that keeps late values from re-filling a window the
        // operator cleared. In-memory only: a cleared-then-restarted sensor
        // loses the guard (a value old enough to predate the clear is also a
        // candidate for the KeepHistory floor).
        internal DateTime? HistoryClearedTo;

        // Server-clock instant of the last expiry TRANSITION that had a value
        // to judge (#1404) — recorded on the transition itself and seeded
        // from the marker row on the cold-load path, which restores
        // IsExpired without a transition. Deliberately NOT the timeout
        // marker's ReceivingTime: the marker-rewrite guard compares that
        // server stamp against the CLIENT-stamped sensor.LastUpdate, so a
        // lagging clock (batched/bar sends) suppresses the rewrite and
        // leaves the marker naming an EARLIER expiry — keying the decision
        // on it re-opens the false "recovered" Ok.
        //
        // ATOMICITY (#1452): backed by a plain long (0 = none) published
        // through Volatile, not by Nullable<DateTime>. The old auto-property
        // was written from the sweep thread and read from the ingestion
        // thread without a barrier, and Nullable<DateTime> is a 16-byte
        // has-flag + ticks pair a torn read can split: HasValue == false over
        // a written instant (the discriminator reads GENUINE -> a false
        // recovery Ok) or HasValue == true over a stale instant (a wrong
        // boundary) — the exact misclassifications this witness exists to
        // prevent. Unlike IsExpired next to it ("tolerated like IsExpired"
        // was the old justification), a bool write IS atomic; a 16-byte
        // struct write is not. In-memory like IsExpired (not persisted); the
        // DateTime? accessor shape is kept for the two writers (the
        // transition itself and the cold-load seed) and the discriminator's
        // "no expiry on record" gate.
        private long _lastExpiryTicks;

        internal DateTime? LastExpiryAt
        {
            get
            {
                var ticks = Volatile.Read(ref _lastExpiryTicks);
                return ticks == 0L ? null : new DateTime(ticks, DateTimeKind.Utc);
            }
            // Ticks stored AS GIVEN — the caller contract is UTC in: both
            // writers (the transition's evaluationTime and the cold-load
            // seed, the marker's server-stamped ReceivingTime) pass
            // DateTime.UtcNow, matching the Utc kind the getter
            // reconstructs. Deliberately no ToUniversalTime() here: it
            // treats an Unspecified-kind value as local and silently
            // shifts the stored instant by the server's UTC offset.
            set => Volatile.Write(ref _lastExpiryTicks, value?.Ticks ?? 0L);
        }

        // Monotone dispatch stamp recorded together with the expiry above
        // (#1452) — the ORDER half of the witness. The
        // discriminator's original comparison, evaluatedValue.ReceivingTime
        // > LastExpiryAt, set two server stamps taken at DIFFERENT pipeline
        // stages against each other: a value's ReceivingTime is stamped when
        // the API thread converts it (BEFORE enqueue), while LastExpiryAt is
        // stamped when the sweep item RUNS (at dequeue). A value that
        // arrives and is enqueued BEHIND the sweep therefore carries an
        // EARLIER ReceivingTime than the expiry it follows, and the genuine
        // recovery's Ok was cancelled. The sweep item and the value item run
        // on the same single-reader product queue, so the queue's dispatch
        // order — value.DeliverySequence > LastExpirySequence — answers "was
        // this value delivered after the expiry decision" exactly: both
        // stamps are monotone increments of the dispatch counter taken in
        // program order, so two values of the SAME batched item are ordered
        // too — the value whose add performed the expiry reads older, and a
        // fresh value after it in the same item reads newer (genuine). Volatile
        // like the ticks: written on the product's queue thread (the
        // transition), read on the same thread by the discriminator, with
        // the barrier covering the maintenance/test threads that can reach
        // the event outside a dispatch. 0 = none; stamped together with
        // _lastExpiryTicks on every TRANSITION, but NOT by the cold-load
        // seed (BaseSensorModelT.LoadHistoryUnderLock sets LastExpiryAt
        // alone and deliberately leaves this at 0) — LastExpiryAt stays
        // the ONLY "expiry on record" gate: treating 0 here as "no expiry
        // on record" would read a cold-loaded expired sensor as GENUINE
        // and send the false recovery Ok that #1404 closed. Values not
        // delivered through the queue (deserialized history rows) also
        // carry DeliverySequence 0 and therefore never read as newer —
        // the cold-load seed of LastExpiryAt expressed the same
        // suppression in wall-clock terms.
        private long _lastExpirySequence;

        internal long LastExpirySequence
        {
            get => Volatile.Read(ref _lastExpirySequence);
            set => Volatile.Write(ref _lastExpirySequence, value);
        }

        public abstract SensorType Type { get; }

        public Dictionary<int, EnumOptionModel> EnumOptions { get; private set; } = new Dictionary<int, EnumOptionModel>();


        public bool IsSingleton { get; private set; }

        public bool AggregateValues { get; private set; }

        public StatisticsOptions Statistics { get; private set; }

        public Integration Integration { get; private set; }

        public DateTime? EndOfMuting { get; private set; }

        public Unit? OriginalUnit { get; private set; }

        public RateDisplayUnit? DisplayUnit { get; protected set; }

        public SensorState State { get; private set; }

        public TableSettingsModel TableSettings { get; private set; } = new();

        public SensorResult? Status
        {
            get
            {
                if (State == SensorState.Muted)
                    return _muteResult;

                return !Policies.SensorResult.IsOk ? Policies.SensorResult : Storage.Result;
            }
        }

        public void Clear(DateTime to) => Storage.Clear(to);

        public PolicyResult Notifications => Policies.NotificationResult;

        public PolicyResult PolicyResult => Policies.PolicyResult;

        public PolicyResult ConfirmationResult => Policies.ConfimationResult;


        // False until Initialize() has published a SUCCESSFUL history load (#1296, #1328). Not a
        // retry gate: the internal latch stays latched on failure (until the bounded
        // RetryFailedHistoryLoad re-arm, #1344) — use for deferring decisions, not for deciding
        // whether to attempt a load.
        internal abstract bool IsHistoryLoaded { get; }

        // True when a load was attempted but failed: the latch stays latched on failure until
        // RetryFailedHistoryLoad reruns the load (bounded, #1344), so between retries
        // self-destroy is disabled for such sensors, not deferred.
        internal abstract bool HistoryLoadFailed { get; }

        // True while a sensor is running on a retry-restored load and nothing has refilled its
        // cache yet: history counts as loaded, but LastValue, Status, IsExpired and the TTL
        // clocks stay unset until the sensor reports. The sweep logs these, so a successful
        // retry does not simply drop the sensor out of the failed-load warning and leave the
        // degraded state invisible (#1344). Latches off for good on the first stored value.
        internal abstract bool HistoryRestoredByRetry { get; }

        // Bounded rerun of a failed history load (#1344): bypasses Initialize()'s _isInitialized
        // gate (the latch itself is not cleared) at most once per backoff interval, from the
        // maintenance sweep only — never from the per-value paths. The three outcomes are
        // distinct because the sweep budgets on them: only Failed cost a database round trip
        // that is worth rationing.
        internal abstract HistoryLoadRetryResult RetryFailedHistoryLoad(DateTime utcNow);

        // Sensor-move merge (#1720): another sensor's history was just copied
        // under this sensor's id. A sensor whose history is already loaded
        // takes the newest copied value into its cache and widens From; one
        // not loaded yet sees the merged rows on its first load anyway.
        internal abstract void RefreshAfterMerge();

        // Mirrors the interval states TimeIsUp can actually fire in (None never fires; a Ticks
        // interval with Ticks <= 0 never fires). Used by ShouldDestroy() and by the sweep's
        // deferred/failed-load counters. Value is never null: CustomSettingsProperty falls back
        // through the parent chain to EmptyValue (TimeIntervalModel.None).
        internal bool SelfDestroyIsActive => IsActive(Settings.SelfDestroy.Value);

        private static bool IsActive(TimeIntervalModel interval) =>
            !interval.IsNone && (!interval.UseTicks || interval.Ticks > 0);

        private static DateTime Newest(DateTime a, DateTime b) => a > b ? a : b;

        public bool ShouldDestroy()
        {
            // IsHistoryLoaded means "a load completed", not just "a load was attempted" — a
            // failed load latches _isInitialized but never publishes, so the guard below also
            // covers permanently failed loads (#1328 review). It does NOT mean Storage mirrors
            // history: for a retry-restored sensor it holds only the activity floor, which is
            // all this predicate needs — see HistoryRestoredByRetry before keying anything else
            // on it. The decision is unknown, not "destroy": defer to the next sweep.
            // Deliberately no Initialize() call here — it would run the policy fan-out and let
            // a predicate emit TTL-expired alerts for a sensor this very check may delete.
            var interval = Settings.SelfDestroy.Value;

            // A table sensor (#1844) keeps no values, so nothing here would ever see it active: its
            // activity is its blocks, which this predicate cannot see. It is never self-destroyed.
            if (Type is SensorType.Table)
                return false;

            if (!IsActive(interval) || !IsHistoryLoaded)
                return false;

            // Storage.To is the newest of the ingestion stamp and the floor a history-load retry
            // restored; MaxValue only for a sensor that never received a value.
            var to = To;

            // With a cached value, the newest of it and To. LastUpdate alone was the hazard: on a
            // sensor whose cache is empty — a retention purge, a history clear, or a retry, which
            // restores the floor but never the cache — AddValueBase accepts the next value
            // whatever its timestamp, its newest-wins guard having no _lastValue to compare
            // against. So one out-of-order value hid the freshly restored floor behind its own
            // old LastUpdate.
            //
            // The timeout marker stays confined to the empty-cache branch: it records when the
            // SERVER noticed the silence (GetTimeoutValue stamps Time = UtcNow), so after a
            // maintenance window it carries the restart instant. Worth taking as the last
            // remaining signal (#1328); as a floor under a sensor that still has a cached value
            // it would postpone every quiet sensor's cleanup by the server's downtime. Marker
            // .Time, not .LastUpdateTime, which copies the previous value's receive time and
            // under-estimates. Details and the retry's one exception: aicontext/features/server.
            var lastActivity = HasData
                ? Newest(LastUpdate, to != DateTime.MaxValue ? to : DateTime.MinValue)
                : Newest(LastTimeout?.Time ?? DateTime.MinValue, to != DateTime.MaxValue ? to : CreationDate);

            return interval.TimeIsUp(lastActivity != DateTime.MinValue ? lastActivity : CreationDate);
        }

        public bool CanSendNotifications => State is SensorState.Available && (!Status?.IsOfftime ?? true);


        public DateTime LastUpdate => Storage.LastValue?.LastUpdateTime ?? DateTime.MinValue;

        public BaseValue LastDbValue => Storage.LastDbValue;

        public BaseValue LastTimeout => Storage.LastTimeout;

        public BaseValue LastValue => Storage?.LastValue;


        public bool HasData => Storage.HasData;


        internal Func<Guid, SensorHistoryRequest, ValueTask<List<BaseValue>>> ReadDataFromDb;
        internal Action<SensorEntity> UpdateFromParentSettings;

        public Action<BaseValue> ReceivedNewValue;


        // Paths the sensor was moved away from (#1718, ADR-0018). Mutated on
        // the owning product's queue thread (move, sweep, removal) and, during
        // a merge (#1720), by the index flip on the occupant's queue under the
        // tree-structure lock. The lock covers every single mutation and the
        // readers on other threads (the ingestion index rebuild, the API). A
        // persist builds its entity from a fresh read, and the move's own write
        // that always follows a flip (or its forced persist) runs after it, so
        // an alias added by a flip is never left unpersisted.
        private readonly List<SensorAlias> _aliases = [];

        public IReadOnlyList<SensorAlias> Aliases
        {
            get
            {
                lock (_aliases)
                    return [.. _aliases];
            }
        }

        internal void AddAlias(SensorAlias alias)
        {
            lock (_aliases)
            {
                _aliases.RemoveAll(a => a.Matches(alias.ProductId, alias.Path));
                _aliases.Add(alias);
            }
        }

        internal SensorAlias RemoveAlias(Guid productId, string path)
        {
            lock (_aliases)
            {
                var index = _aliases.FindIndex(a => a.Matches(productId, path));

                if (index < 0)
                    return null;

                var alias = _aliases[index];
                _aliases.RemoveAt(index);

                return alias;
            }
        }

        internal SensorAlias GetAlias(Guid productId, string path)
        {
            lock (_aliases)
                return _aliases.Find(a => a.Matches(productId, path));
        }


        public BaseSensorModel(SensorEntity entity) : base(entity)
        {
            if (entity.Settings is not null)
                Settings.SetSettings(entity.Settings);

            if (entity.TableSettings is not null)
                TableSettings = new TableSettingsModel(entity.TableSettings);
            
            State = (SensorState)entity.State;
            OriginalUnit = (Unit?)entity.OriginalUnit;
            Integration = (Integration)entity.Integration;
            Statistics = (StatisticsOptions)entity.Statistics;
            AggregateValues = entity.AggregateValues;
            IsSingleton = entity.IsSingleton;
            EndOfMuting = entity.EndOfMuting > 0L ? new DateTime(entity.EndOfMuting) : null;

            if (entity.Aliases is { Count: > 0 })
                foreach (var alias in entity.Aliases)
                    _aliases.Add(new SensorAlias(alias));
            
            if (entity.EnumOptions != null)
            {
                foreach (var option in entity.EnumOptions)
                {
                    EnumOptions.TryAdd(option.Key, new EnumOptionModel(option.Value));
                }
            }

        }

        internal abstract BaseValue GetEmptyValue();

        public void Cut(DateTime time)
        {
            Storage.Cut(time);
        }

        // Min-only counterpart of Cut for the #1441 direct out-of-order write:
        // lowers From to a newly stored row that precedes it, so history
        // clears and the retention pass (both bounded below by From) can
        // still reach that row. No-op when the value is at/above From.
        internal void WidenFrom(DateTime time)
        {
            Storage.WidenFrom(time);
        }

        public Task<List<BaseValue>> GetHistoryData(SensorHistoryRequest request) => ReadDataFromDb?.Invoke(Id, request).AsTask() ?? Task.FromResult(new List<BaseValue>());


        protected override void UpdateTTLs(List<PolicyUpdate> updates, InitiatorInfo initiator) => Policies.UpdateTTLs(updates, initiator);

        internal abstract void Revalidate();

        internal abstract bool TryAddValue(BaseValue value);

        internal abstract bool TryAddValue(BaseValue value, out AddValueResult result);

        internal abstract bool TryUpdateLastValue(BaseValue value);


        internal abstract IEnumerable<BaseValue> Convert(List<byte[]> valuesBytes);

        internal abstract BaseValue Convert(byte[] bytes);

        internal abstract BaseValue ConvertFromJson(string data);

        internal abstract void Initialize();


        // policyFailures (#1401/#1563): optional per-policy failure collector
        // of the template-apply path — one entry per update the sensor's
        // policy collection refused (Rejected) or failed to re-evaluate after
        // applying it (EvaluationError; the policy applied and persisted).
        // Null for every other caller (the aggregate error string is all they
        // ever had).
        internal bool TryUpdate(SensorUpdate update, out string error, List<PolicyUpdateFailure> policyFailures = null)
        {
            Update(update);

            TableSettings.MaxCommentHideSize = UpdateProperty(TableSettings.MaxCommentHideSize, update.MaxCommentHideSize ?? TableSettings.MaxCommentHideSize, update.Initiator);
            TableSettings.IsHideEnabled = UpdateProperty(TableSettings.IsHideEnabled, update.IsHideEnabled ?? TableSettings.IsHideEnabled, update.Initiator);
            
            Statistics = UpdateProperty(Statistics, update.Statistics ?? Statistics, update.Initiator);
            Integration = UpdateProperty(Integration, update.Integration ?? Integration, update.Initiator);
            OriginalUnit = UpdateProperty(OriginalUnit, update.SelectedUnit ?? OriginalUnit, update.Initiator, "Unit");
            IsSingleton = UpdateProperty(IsSingleton, update.IsSingleton ?? IsSingleton, update.Initiator, "Singleton");
            AggregateValues = UpdateProperty(AggregateValues, update.AggregateValues ?? AggregateValues, update.Initiator, "Aggregate values");
            DisplayUnit = UpdateProperty(DisplayUnit, update.DisplayUnit ?? DisplayUnit, update.Initiator);

            State = UpdateProperty(State, update.State ?? State, update.Initiator, forced: true, update: update, oldModel: this);
            EndOfMuting = UpdateProperty(EndOfMuting, update.EndOfMutingPeriod, update.Initiator, "End of muting", true);

            if (State == SensorState.Available)
                EndOfMuting = null;

            error = null;

            if (update.Policies != null)
                Policies.TryUpdate(update.Policies, update.Initiator, out error, policyFailures);


            if (update.EnumOptions != null)
            {
                if (EnumOptions.Count == 0 || update.Initiator.IsForceUpdate)
                {
                    foreach (var enumOption in update.EnumOptions)
                    {
                        EnumOptions.TryAdd(enumOption.Key, new EnumOptionModel(enumOption));
                    }
                }
            }

            return string.IsNullOrEmpty(error);
        }


        internal void ResetSensor()
        {
            Policies.Reset();
            Storage.Clear();
        }

        internal SensorEntity ToEntity() => new()
        {
            Id = Id.ToString(),
            AuthorId = AuthorId.ToString(),
            ProductId = Parent.Id.ToString(),
            DisplayName = DisplayName,
            Description = Description,
            CreationDate = CreationDate.Ticks,
            Type = (byte)Type,
            State = (byte)State,
            Statistics = (int)Statistics,
            IsSingleton = IsSingleton,
            Integration = (int)Integration,
            OriginalUnit = (int?)OriginalUnit,
            DisplayUnit = (int?)DisplayUnit,
            AggregateValues = AggregateValues,
            Policies = Policies.Select(u => u.Id.ToString()).ToList(),
            EndOfMuting = EndOfMuting?.Ticks ?? 0L,
            Settings = Settings.ToEntity(),
            TTLPolicies = Policies.TTLPolicies.Select(p => p.ToEntity()).ToList(),
            ChangeTable = ChangeTable.ToEntity(),
            EnumOptions = EnumOptions?.ToDictionary(k => k.Key, v => v.Value.ToEntity()),
            TableSettings = TableSettings.ToEntity(),
            Aliases = AliasEntities(),
            Table = ToTableEntity(),
        };

        // The schema of a table sensor (#1844); null for every other kind.
        internal virtual TableSensorEntity ToTableEntity() => null;

        private List<SensorAliasEntity> AliasEntities()
        {
            lock (_aliases)
                return _aliases.Count == 0 ? null : _aliases.Select(a => a.ToEntity()).ToList();
        }

        /// <summary>Records the alias hits <paramref name="written"/> carried as persisted; call after the write returned.</summary>
        internal void MarkAliasHitsPersisted(SensorEntity written)
        {
            if (written?.Aliases is null)
                return;

            lock (_aliases)
                foreach (var entity in written.Aliases)
                    foreach (var alias in _aliases)
                        if (string.Equals(alias.ProductId.ToString(), entity.ProductId, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(alias.Path, entity.Path, StringComparison.Ordinal))
                            alias.MarkPersisted(entity.LastHit);
        }

        protected virtual int GetDisplayCoeff()
        {
            return 1;
        }

        public virtual BaseValue ToDisplayValue(BaseValue value) => value;

    }
}