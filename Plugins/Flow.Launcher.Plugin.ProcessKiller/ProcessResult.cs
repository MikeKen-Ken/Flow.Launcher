using Flow.Launcher.Plugin.SharedModels;

namespace Flow.Launcher.Plugin.ProcessKiller
{
    internal sealed record ProcessSnapshot(int Id, string Name, string Path, long? StartTimeUtcTicks = null);

    internal class ProcessResult(ProcessSnapshot process, int score, string title, MatchResult match, string tooltip)
    {
        public ProcessSnapshot Process { get; } = process;

        public int Score { get; } = score;

        public string Title { get; } = title;

        public MatchResult TitleMatch { get; } = match;

        public string Tooltip { get; } = tooltip;
    }
}
