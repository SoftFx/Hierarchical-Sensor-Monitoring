using System;
using HSMServer.Core.LogStore;
using Xunit;

namespace HSMServer.Core.Tests.LogStore
{
    // The addresses readers outside HSM are given (#2042, #2039): never a write address, never one that may hold a password.
    public class LogQueryAddressesTests
    {
        private static LogStoreTarget Existing(string storageClass, string queryUrl = null, string uiUrl = null) => new()
        {
            ClassName = storageClass,
            WriteUri = new Uri($"https://write.logs.example.com/{storageClass}"),
            Write = new LogStoreLogin("writer", "write-secret-file"),
            AccountId = 0,
            ProjectId = 0,
            StreamFields = ["product", "host", "module", "kind"],
            NameField = "product",
            ReadUri = new Uri($"http://vl-{storageClass}.internal:9428"),
            Read = new LogStoreLogin("reader", "read-secret-file"),
            QueryUri = queryUrl is null ? null : new Uri(queryUrl),
            UiUri = uiUrl is null ? null : new Uri(uiUrl),
            IsBundled = false,
        };

        private static LogStoreOptions Existing(params LogStoreTarget[] targets) => new() { Mode = LogStoreMode.Existing, Targets = targets };

        internal static LogStoreOptions ExistingStore() => Existing(
            Existing("short", "https://logs.example.com/short", "https://logs.example.com/short/select/vmui"),
            Existing("long", "https://logs.example.com/long"));

        private static LogStoreOptions BundledStore()
        {
            LogStoreTarget At(string name) => new()
            {
                ClassName = name,
                WriteUri = new Uri($"https://hsm.example.com/logs/{name}"),
                Write = new LogStoreLogin("tenant-0-0", $"logs-{name}-0-0"),
                AccountId = 0,
                ProjectId = 0,
                StreamFields = LogStoreOptions.BundledStreamFields,
                NameField = LogStoreOptions.BundledNameField,
                ReadUri = new Uri($"http://logs-{name}:9428/logs/{name}"),
                IsBundled = true,
            };

            return new() { Mode = LogStoreMode.Bundled, Targets = [At("short"), At("long")] };
        }


        [Fact]
        public void AnExistingStore_IsReadStraight_AtItsQueryAddress_UnderItsOwnAccess()
        {
            var store = ExistingStore();

            Assert.Equal(new LogQueryAddress
            {
                Via = "store",
                Url = "https://logs.example.com/short",
                Ui = "https://logs.example.com/short/select/vmui",
                Auth = "storeLogin",
            }, new StoreQueryAddresses(store).Of(store.Targets[0]));
        }

        [Fact]
        public void AnExistingStoreWithoutAQueryAddress_CannotBeRead_AndNeitherItsReadNorWriteAddressIsGiven()
        {
            var store = Existing(Existing("short", uiUrl: "https://logs.example.com/short/select/vmui"));

            Assert.Equal(new LogQueryAddress { Via = "store", Auth = "storeLogin", Unavailable = StoreQueryAddresses.NoReadAddressUnavailable },
                new StoreQueryAddresses(store).Of(store.Targets[0]));
        }

        [Fact]
        public void AnAddressWithAUserPart_IsNeverGiven()
        {
            var queryWithUser = Existing("short", "https://u:s3cret-query@logs.example.com", "https://ui.example.com");
            var uiWithUser = Existing("long", "https://logs.example.com/long", "https://u:s3cret-ui@ui.example.com");
            var addresses = new StoreQueryAddresses(Existing(queryWithUser, uiWithUser));

            Assert.Equal(new LogQueryAddress { Via = "store", Auth = "storeLogin", Unavailable = StoreQueryAddresses.UserPartUnavailable },
                addresses.Of(queryWithUser));
            Assert.Equal(new LogQueryAddress { Via = "store", Url = "https://logs.example.com/long", Auth = "storeLogin" }, addresses.Of(uiWithUser));
        }

        [Fact]
        public void TheBundledStore_CannotBeReadFromOutside_ExceptThroughTheReadGate()
        {
            var store = BundledStore();

            Assert.All(store.Targets, t => Assert.Equal(
                new LogQueryAddress { Via = "none", Auth = "none", Unavailable = "read only through HSM's read gate" }, new StoreQueryAddresses(store).Of(t)));
        }

        /// <summary>
        /// The bundled store is read through HSM's read gate (#2039): the class's route on HSM's own address, vmui beside
        /// it, with an HSM token. Any other store keeps its own address.
        /// </summary>
        [Fact]
        public void TheReadGate_GivesHsmsOwnAddress_ForTheBundledStore_AndLeavesAnyOtherStoreAlone()
        {
            var store = BundledStore();
            var addresses = new LogGateQueryAddresses(store);

            Assert.All(store.Targets, t => Assert.Equal(new LogQueryAddress
            {
                Via = "gate",
                Url = $"https://hsm.example.com/logs/{t.ClassName}",
                Ui = $"https://hsm.example.com/logs/{t.ClassName}/select/vmui/",
                Auth = "hsmToken",
            }, addresses.Of(t)));

            var existing = ExistingStore();

            Assert.All(existing.Targets, t => Assert.Equal(new StoreQueryAddresses(existing).Of(t), new LogGateQueryAddresses(existing).Of(t)));
        }

        [Fact]
        public void TheReadPath_SaysHowTheStoreIsReached()
        {
            Assert.Equal("store", new StoreQueryAddresses(ExistingStore()).ReadPath);
            Assert.Equal("none", new StoreQueryAddresses(BundledStore()).ReadPath);
            Assert.Equal("off", new StoreQueryAddresses(LogStoreOptions.Off).ReadPath);
            Assert.Equal("gate", new LogGateQueryAddresses(BundledStore()).ReadPath);
        }
    }
}
