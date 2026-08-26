using TorrentBot.Engine.Jobs;

namespace TorrentBot.Engine.Notifications;

public interface IDownloadCompletionNotifier
{
    void Notify(DownloadCompletedEvent completedEvent);
}
