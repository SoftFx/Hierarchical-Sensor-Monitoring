using HSMCommon.Constants;
using HSMDatabase.AccessManager.DatabaseEntities;
using HSMServer.Core.Cache.UpdateEntities;
using System;

namespace HSMServer.Core.Model
{
    [Flags]
    public enum KeyPermissions : long
    {
        CanSendSensorData = 1,
        CanAddNodes = 2,
        CanAddSensors = 4,
        CanReadSensorData = 8,

        // Only an agent whose key has it receives the host log configuration, which carries the
        // log store's write logins (#2037). Granted by administrators only and never part of
        // FullPermissions: a new default key gets no log configuration until an administrator
        // (or the agent's shipping switch, step 5) grants it. A server that
        // predates the flag keeps the bit as it loads it and drops it only when an
        // administrator re-permissions the key there.
        // Bit 16 means nothing and stays unused: it was CanUseGrafana in server 3.16.3 (whose
        // default keys were stored as 31) and servers 2.11.6..2.12.2 stored their default keys
        // as 16, so keys carrying it are in databases. 32 was never written by any release.
        CanSendLogs = 32,
    }

    public enum KeyState : byte
    {
        Active = 0,
        Expired = 1,
        Blocked = 7
    }


    public class AccessKeyModel
    {
        internal static InvalidAccessKey InvalidKey { get; } = new();


        // The four permissions a default key has always had, written out: computed from the
        // number of members it grew with every new flag, which would hand log sending to every
        // new default key and stop calling the existing default keys "Full".
        public static KeyPermissions FullPermissions { get; } =
            KeyPermissions.CanSendSensorData | KeyPermissions.CanAddNodes | KeyPermissions.CanAddSensors | KeyPermissions.CanReadSensorData;


        public Guid Id { get; }

        public Guid? AuthorId { get; }

        public Guid ProductId { get; }

        public DateTime CreationTime { get; }

        public DateTime ExpirationTime { get; init; }

        public KeyState State { get; private set; }

        public KeyPermissions Permissions { get; private set; }

        public string DisplayName { get; private set; }

        public DateTime LastUseTime { get; private set; }

        public string LastIP { get; private set; }


        public bool IsExpired => DateTime.UtcNow >= ExpirationTime;

        public bool IsMaster => ProductId == Guid.Empty;


        protected AccessKeyModel()
        {
            Id = Guid.NewGuid();
            CreationTime = DateTime.UtcNow;
        }

        private AccessKeyModel(ProductModel product) : this()
        {
            AuthorId = product.AuthorId;
            ProductId = product.Id;
            State = KeyState.Active;
            Permissions = FullPermissions;
            DisplayName = CommonConstants.DefaultAccessKey;
            ExpirationTime = DateTime.MaxValue;
        }

        public AccessKeyModel(AccessKeyEntity entity)
        {
            Id = Guid.Parse(entity.Id);
            AuthorId = Guid.TryParse(entity.AuthorId, out var authorId) ? authorId : null;
            ProductId = Guid.Parse(entity.ProductId);
            State = (KeyState)entity.State;
            Permissions = (KeyPermissions)entity.Permissions;
            DisplayName = entity.DisplayName;
            CreationTime = new DateTime(entity.CreationTime);
            ExpirationTime = new DateTime(entity.ExpirationTime);
        }

        public AccessKeyModel(Guid authorId, Guid productId) : this()
        {
            AuthorId = authorId;
            ProductId = productId;
        }


        public AccessKeyModel Update(AccessKeyUpdate model)
        {
            if (model.DisplayName != null)
                DisplayName = model.DisplayName;

            if (model.Permissions.HasValue)
                Permissions = model.Permissions.Value;

            if (model.State.HasValue)
                State = model.State.Value;

            return this;
        }

        public void UpdateUsageInfo(string lastIP, DateTime time)
        {
            LastUseTime = time == DateTime.MinValue ? LastUseTime : time;
            LastIP = lastIP ?? LastIP;
        }

        public virtual bool IsValidState(out string message) => !CheckBlocked(out message) && !CheckExpired(out message);

        public virtual bool IsValid(KeyPermissions permissions, out string message) =>
             IsValidState(out message) && IsHasPermissions(permissions, out message);


        internal AccessKeyEntity ToAccessKeyEntity() =>
            new()
            {
                Id = Id.ToString(),
                AuthorId = AuthorId.ToString(),
                ProductId = ProductId.ToString(),
                State = (byte)State,
                Permissions = (long)Permissions,
                DisplayName = DisplayName,
                CreationTime = CreationTime.Ticks,
                ExpirationTime = ExpirationTime.Ticks,
            };

        internal static AccessKeyModel BuildDefault(ProductModel product) => new(product);

        internal bool IsHasPermissions(KeyPermissions expectedPermissions, out string message)
        {
            var common = expectedPermissions & Permissions;
            message = string.Empty;

            if (common != expectedPermissions)
                message = $"AccessKey doesn't have {expectedPermissions & ~common}.";


            return string.IsNullOrEmpty(message);
        }

        internal bool CheckExpired(out string message)
        {
            message = string.Empty;

            if (ExpirationTime < DateTime.UtcNow)
            {
                message = "AccessKey expired.";
                State = KeyState.Expired;
            }

            return !string.IsNullOrEmpty(message);
        }

        internal bool CheckBlocked(out string message)
        {
            message = string.Empty;

            if (State == KeyState.Blocked)
                message = "AccessKey is blocked.";

            return !string.IsNullOrEmpty(message);
        }
    }

    public class InvalidAccessKey : AccessKeyModel
    {
        // The stand-in for an UNKNOWN key carries default expiration
        // (DateTime.MinValue), so the inherited state check mislabeled it as
        // expired ("AccessKey expired.") — the real reason is that the key
        // does not exist (#1649).
        public override bool IsValidState(out string message)
        {
            message = "Key is invalid.";

            return false;
        }

        // IsValid inherits: the invalid state short-circuits the permission
        // arm and answers the same message.
    }
}