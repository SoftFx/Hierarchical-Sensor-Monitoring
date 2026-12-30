using HSMServer.Model.Authentication;
using System.Linq;

namespace HSMServer.Helpers
{
    public static class UserRoleHelper
    {
        public static bool IsProductCRUDAllowed(User user)
        {
            return user.IsAdmin;
        }

        public static bool IsUsersPageAllowed(User user)
        {
            return user.IsAdmin;
        }

        public static bool IsUserCRUDAllowed(User user)
        {
            return user.IsAdmin;
        }

        public static bool IsAllProductsTreeAllowed(User user)
        {
            return user.IsAdmin;
        }

        public static bool IsAllSensorsAllowed(User user)
        {
            return user.IsAdmin;
        }

        public static bool IsConfigurationPageAllowed(User user)
        {
            return user.IsAdmin;
        }

        // The Downloads page hands out bundles that carry a product access key; its endpoints are admin-only (#1550).
        public static bool IsDownloadsPageAllowed(User user)
        {
            return user.IsAdmin;
        }

        // The product logs administration page (#2043): its actions are admin-only, and so is the service behind them.
        public static bool IsProductLogsPageAllowed(User user)
        {
            return user.IsAdmin;
        }

        public static bool IsChatsPageAllowed(User user)
        {
            return user.IsAdmin;
        }

        public static bool IsManager(User user)
        {
            return user.ProductsRoles.Any(x => x.Item2 == ProductRoleEnum.ProductManager);
        }
    }
}
