namespace HSMServer.Constants
{
    public static class ViewConstants
    {
        //ToDo: get from configuration
        public const string ApiSwagger = "/api/swagger/index.html";

        // Client-onboarding docs for the /mcp endpoint, linked from the token dialog.
        public const string McpWikiUrl = "https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/wiki/MCP";

        public const string HomeController = "Home";
        public const string DashboardsController = "Dashboards";
        public const string AlertsController = "Alerts";
        public const string AlertTemplatesController = "AlertTemplates";
        public const string AlertSchedulesController = "AlertSchedules";
        public const string AccountController = "Account";
        public const string ProductController = "Product";
        public const string FoldersController = "Folders";
        public const string ConfigurationController = "Configuration";
        public const string AccessKeysController = "AccessKeys";
        public const string NotificationsController = "Notifications";
        public const string HistoryController = "SensorHistory";
        public const string JournalController = "Journal";
        public const string ProfileController = "Profile";
        public const string ApiTokensAdminController = "ApiTokensAdmin";
        public const string DownloadsController = "Downloads";
        public const string ProductLogsController = "ProductLogs";

        public const string LogoutAction = "Logout";
        public const string RegistrationAction = "Registration";

        public const string IndexAction = "Index";

        public const string CreateTokenAction = "CreateToken";
        public const string RenameTokenAction = "RenameToken";
        public const string RotateTokenAction = "RotateToken";
        public const string RevokeTokenAction = "RevokeToken";

        public const string UserTokenSummaryAction = "UserTokenSummary";
        public const string RevokeUserTokensAction = "RevokeUserTokens";

        public const string RemoveProductAction = "RemoveProduct";
        public const string EditProductAction = "EditProduct";

        public const string UsersAction = "Users";
        public const string CreateUserAction = "CreateUser";
        public const string RemoveUserAction = "RemoveUser";
        public const string UpdateUserAction = "UpdateUser";

        public const string AddUserRightAction = "AddUserRight";
        public const string EditUserRoleAction = "EditUserRole";
        public const string RemoveUserRoleAction = "RemoveUserRole";
        public const string InviteAction = "Invite";
    }
}