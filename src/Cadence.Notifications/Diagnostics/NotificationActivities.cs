using System.Diagnostics;

namespace Cadence.Notifications.Diagnostics;

public static class NotificationActivities
{
    public const string SourceName = "Cadence.Notifications";
    public static readonly ActivitySource Source = new(SourceName);
}
