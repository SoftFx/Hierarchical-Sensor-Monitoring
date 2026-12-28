using HSMServer.Model.Authentication;
using HSMServer.Model.TreeViewModel;
using System.Collections.Generic;
using System.Linq;

namespace HSMServer.Dashboards
{
    /// <summary>
    /// The dashboards as one web user may read them (#2212).
    /// <para>
    /// A dashboard is a process-wide object, like the tree: it holds sources of every product, so an
    /// id found in the dashboard storage says nothing about the caller. The pages, the partials and
    /// the feeds of a dashboard are built from what this class hands out for the user, and the reading
    /// actions of <see cref="Controllers.DashboardsController"/> answer "not found" for a dashboard, a
    /// panel or a source the user cannot see.
    /// </para>
    /// <para>
    /// The rule is the one the tree is built by (<see cref="UserTreeAccess.IsRootProductVisibleTo"/>):
    /// a source is visible to a user who is an admin or holds any role on the root product of its
    /// sensor. A panel is visible to a user who is not an admin with its first visible source, and a
    /// dashboard with its first visible panel; one that has nothing to show them is not shown to them
    /// at all. An admin sees every dashboard and panel as it is, an empty one too: it is theirs to
    /// fill. Whether the user may CHANGE a dashboard is the second rule and not this class's: that is
    /// the admins' alone (<c>[AuthorizeIsAdmin]</c> on every mutating action).
    /// </para>
    /// </summary>
    public static class DashboardAccess
    {
        public static bool IsVisibleTo(this PanelDatasource source, User user) =>
            user is not null && UserTreeAccess.IsRootProductVisibleTo(user, source.Sensor.Root.Id);

        /// <summary>The sources of the panel the user may see. Nothing on the panel changes.</summary>
        public static IEnumerable<PanelDatasource> VisibleSources(this Panel panel, User user) =>
            panel.Sources.Select(pair => pair.Value).Where(source => source.IsVisibleTo(user));

        public static bool IsVisibleTo(this Panel panel, User user)
        {
            if (user is { IsAdmin: true })
                return true;

            foreach (var (_, source) in panel.Sources)
                if (source.IsVisibleTo(user))
                    return true;

            return false;
        }

        /// <summary>The panels of the dashboard the user may see. Nothing on the dashboard changes.</summary>
        public static IEnumerable<Panel> VisiblePanels(this Dashboard dashboard, User user) =>
            dashboard.Panels.Select(pair => pair.Value).Where(panel => panel.IsVisibleTo(user));

        public static bool IsVisibleTo(this Dashboard dashboard, User user)
        {
            if (user is { IsAdmin: true })
                return true;

            foreach (var (_, panel) in dashboard.Panels)
                if (panel.IsVisibleTo(user))
                    return true;

            return false;
        }
    }
}
