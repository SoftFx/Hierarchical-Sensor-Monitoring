using HSMServer.Core.Model;
using HSMServer.Model.TreeViewModel;
using System;
using HSMServer.Extensions;

namespace HSMServer.Model.AccessKeysViewModels
{
    public sealed class AccessKeyViewModel
    {
        public Guid Id { get; }

        public ProductNodeViewModel ParentProduct { get; }
        
        public Guid? AuthorId { get; }

        public string ExpirationDate { get; }


        public KeyState State { get; private set; }

        public string DisplayName { get; private set; }

        public string Permissions { get; private set; }

        // The log store's write login can be fetched with such a key (#2037): administrators only see it.
        public bool CanSendLogs { get; private set; }

        // The log key of a product (#2034) has no right the edit form knows.
        public bool IsLogKey { get; private set; }

        public string NodePath => ParentProduct?.FullPath;

        public string StatusTitle { get; private set; }
        

        public string LastIP { get; private set; }
        
        public DateTime LastUseTime { get; private set; }


        internal AccessKeyViewModel(AccessKeyModel accessKey, ProductNodeViewModel parent, Guid? authorId)
        {
            Id = accessKey.Id;
            ParentProduct = parent;
            AuthorId = authorId;
            LastIP = accessKey.LastIP;
            LastUseTime = accessKey.LastUseTime;
            ExpirationDate = BuildExpiration(accessKey.ExpirationTime);

            Update(accessKey);
        }

        internal void Update(AccessKeyModel accessKey)
        {
            DisplayName = accessKey.DisplayName;
            Permissions = BuildPermissions(accessKey.Permissions);
            CanSendLogs = accessKey.Permissions.HasFlag(KeyPermissions.CanSendLogs);
            IsLogKey = accessKey.Permissions == KeyPermissions.CanSendLogs;
            State = accessKey.State;
            StatusTitle = $"Status : {State}{Environment.NewLine}Expiration date : {ExpirationDate}";

            LastIP = accessKey.LastIP;
            LastUseTime = accessKey.LastUseTime;
        }

        internal static string BuildExpiration(DateTime expirationTime) =>
            expirationTime == DateTime.MaxValue
                ? nameof(AccessKeyExpiration.Unlimited)
                : expirationTime.ToDefaultFormat();

        internal static string BuildPermissions(KeyPermissions permissions) =>
            permissions == AccessKeyModel.FullPermissions ? "Full"
            // What the right is: the key sends no log line, the agent gets its log settings with it (#2034).
            : permissions == KeyPermissions.CanSendLogs ? "Log settings only (for an agent)"
            : permissions.ToString().Replace(nameof(KeyPermissions.CanSendLogs), "log settings");
    }
}