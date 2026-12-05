using YTDLPHost.Native;

namespace YTDLPHost.Subtitles
{
    /// <summary>Asks "which subtitle tracks does this video have?" without downloading anything.</summary>
    public interface ISubtitleLister
    {
        /// <exception cref="SubtitleListException">The video could not be inspected; the message is safe to show to the user.</exception>
        Task<SubtitleListing> ListAsync(string url, DownloadAuth? auth, CancellationToken cancellationToken);
    }

    public sealed class SubtitleListException : Exception
    {
        public SubtitleListException(string message, Exception? inner = null) : base(message, inner) { }
    }
}
