using System.Collections.Concurrent;
using Keen.Game2.Simulation.GameSystems.UserMessages;
using Keen.Game2.Simulation.Utils;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.Library.Localization;
using Keen.VRage.Library.Utils;
using SE2Core;

namespace SE2LootAll.Game;

/// <summary>
/// On-screen notices through the game's own user-message popups (SE2 4.0 has no chat). Texts are
/// served by the GetText prefix in Hooks under plugin-owned keys. Post from any thread; shown on
/// the engine thread by Flush (1 Hz pump, plus right after a loot finishes).
/// </summary>
internal static class Notify
{
    private const string Title = "Loot All";
    private static readonly ConcurrentQueue<string> Pending = new();
    private static readonly ConcurrentDictionary<string, string> Texts = new();
    private static int _counter;

    public static void Post(string line)
    {
        Log.Write($"Notice: {line}");
        Pending.Enqueue(line);
        while (Pending.Count > 16 && Pending.TryDequeue(out _)) { }
        // Show it now rather than at the next 1 Hz pump - but only ever from the engine thread.
        try
        {
            if (VRageCore.HasValue)
                Singleton<VRageCore>.Instance.UpdateQueue.Enqueue(() => Hooks.Messages.Run(Flush));
        }
        catch { }
    }

    public static void Flush()
    {
        var client = Sessions.Client;
        if (client == null || Pending.IsEmpty)
            return;
        var messages = client.Get<IUserMessages>();
        if (messages == null)
        {
            Pending.Clear();
            return;
        }
        while (Pending.TryDequeue(out var line))
        {
            messages.DisplayMessage(new UserMessage
            {
                TitleId = Key(Title),
                ContentId = Key(line),
                Type = UserMessageType.Game,
                TextTimeout = TimeSpan.FromSeconds(4),
            });
        }
    }

    private static LocKey Key(string text)
    {
        string key = $"LootAll.Text{Interlocked.Increment(ref _counter) % 64}";
        Texts[key] = text;
        return new LocKey { TextId = StringId.Get(key) };
    }

    public static bool TryGetText(LocKey key, out string text)
    {
        text = "";
        string? s = key.TextId.String;
        return s != null && s.StartsWith("LootAll.", StringComparison.Ordinal) && Texts.TryGetValue(s, out text!);
    }
}
