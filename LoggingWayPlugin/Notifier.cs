using Dalamud.Interface.ImGuiNotification;

namespace LoggingWayPlugin;

// Safe to call from any thread, the toast is created on the framework thread
public static class Notifier
{
    public static void Show(string content, NotificationType type = NotificationType.Info, Action? onClick = null) =>
        _ = Service.Framework.RunOnFrameworkThread(() =>
        {
            var notification = Service.NotificationManager.AddNotification(new Notification
            {
                Title = "LoggingWay",
                Content = onClick == null ? content : content + "\nClick to open",
                Type = type,
            });
            if (onClick != null)
                notification.Click += _ =>
                {
                    onClick();
                    notification.DismissNow();
                };
        });
}
