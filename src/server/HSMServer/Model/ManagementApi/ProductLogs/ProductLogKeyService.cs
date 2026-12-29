using System;
using System.Collections.Generic;
using System.Linq;
using HSMServer.Core.Cache;
using HSMServer.Core.Cache.UpdateEntities;
using HSMServer.Core.Journal;
using HSMServer.Core.Model;
using HSMServer.Core.TableOfChanges;
using HSMServer.Model.ManagementApi.Alerts;

namespace HSMServer.Model.ManagementApi.ProductLogs
{
    /// <summary>The log key of a product. The id is the credential: it is answered to an administrator's own request only.</summary>
    public sealed record LogKeyDto(Guid Id, string Name)
    {
        // Never the key, whoever formats this.
        public override string ToString() => $"log key '{Name}'";
    }


    /// <summary>
    /// A key that can do one thing, get a product's log settings, for an agent that belongs to another product (#2034, owner
    /// 2026-12-29). The applications' own keys stay without that right: they lie in every application's configuration, and
    /// the settings carry the log store's write login.
    /// </summary>
    public sealed class ProductLogKeyService(ITreeValuesCache cache, IJournalService journal)
    {
        public const string KeyName = "Logs";

        private static readonly NLog.Logger _logger = NLog.LogManager.GetCurrentClassLogger();

        private readonly object _lock = new();


        /// <summary>The product's log key, made at the first request; a blocked or expired one is replaced by a new one.</summary>
        public PolicyWriteResult<LogKeyDto> GetOrCreate(Guid productId, Guid authorId, InitiatorInfo initiator, IProductLogsAccess access)
        {
            if (!access.CanWrite)
                return PolicyWriteResult<LogKeyDto>.Fail(PolicyWriteOutcome.Forbidden, message: PolicyWriteResult.WriteDeniedMessage);

            lock (_lock)
            {
                if (cache.GetProduct(productId) is not { IsRoot: true } product)
                    return PolicyWriteResult<LogKeyDto>.Fail(PolicyWriteOutcome.NotFound);

                var keys = product.AccessKeys.Values.ToList();
                var key = keys.Where(k => k.Permissions == KeyPermissions.CanSendLogs && k.State == KeyState.Active && !k.IsExpired)
                    .OrderBy(k => k.CreationTime).FirstOrDefault();

                if (key is null)
                {
                    key = cache.AddAccessKey(new AccessKeyModel(authorId, productId) { ExpirationTime = DateTime.MaxValue }
                        .Update(new AccessKeyUpdate { DisplayName = FreeName(keys), Permissions = KeyPermissions.CanSendLogs }));

                    if (key is null)
                        return PolicyWriteResult<LogKeyDto>.Fail(PolicyWriteOutcome.Conflict, message: "The log key could not be created.");

                    Journal(productId, key.DisplayName, initiator);
                }

                return PolicyWriteResult<LogKeyDto>.Ok(new LogKeyDto(key.Id, key.DisplayName));
            }
        }


        private static string FreeName(IReadOnlyList<AccessKeyModel> keys)
        {
            var taken = keys.Select(k => k.DisplayName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var name = KeyName;

            for (var i = 2; taken.Contains(name); i++)
                name = $"{KeyName} {i}";

            return name;
        }

        // The name only: the journal is no place for a credential.
        private void Journal(Guid productId, string name, InitiatorInfo initiator)
        {
            try
            {
                journal.AddRecord(new JournalRecordModel(productId, initiator)
                {
                    Enviroment = "Create log key",
                    PropertyName = "accessKey",
                    NewValue = name,
                    Kind = JournalKinds.TreeCrud,
                    ProductId = productId.ToString(),
                });
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, $"Cannot journal the new log key of product '{productId}'.");
            }
        }
    }
}
