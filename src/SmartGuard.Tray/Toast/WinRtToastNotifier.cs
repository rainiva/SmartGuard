using SmartGuard.Configuration.Shell;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace SmartGuard.Tray.Toast;

public sealed class WinRtToastNotifier : IToastNotifier
{
  internal static string NormalizeTag(string tag)
    => string.IsNullOrEmpty(tag) || tag.Length <= 16 ? (tag ?? string.Empty) : tag[..16];

  public bool TryShow(string title, string body, string tag)
  {
    if (string.IsNullOrWhiteSpace(title)) return false;
    try
    {
      var xml = ToastNotificationXmlBuilder.Build(title, body);
      var doc = new XmlDocument();
      doc.LoadXml(xml);
      var toast = new ToastNotification(doc) { Tag = NormalizeTag(tag) };
      var notifier = ToastNotificationManager.CreateToastNotifier(SmartGuardToastAppId.AppId);
      notifier.Show(toast);
      return true;
    }
    catch
    {
      return false;
    }
  }
}
