using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Keen.Game2.Client.GameSystems.Blueprints;
using Keen.Game2.Simulation.GameSystems.Blueprints;
using Keen.Game2.Simulation.GameSystems.UserMessages;
using Keen.Game2.Simulation.Utils;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.Library.Localization;
using Keen.VRage.Library.Utils;
using SE2Core;
using SE2MergedProjects;
using KTask = Keen.VRage.Library.Threading.Task;
using KTaskExtensions = Keen.VRage.Library.Threading.TaskExtensions;

namespace SE2HostileScavengers.Game;

/// <summary>
/// Client-side half (engine thread): shows the scavengers' lines as notifications, reads the
/// summon/dismiss keys, and loads "bp:" blueprint ship templates.
/// </summary>
internal static class ScavClient
{
    /// <summary>Loaded blueprint templates by blueprint name (data only; the server deep-clones one per raid).</summary>
    public static readonly ConcurrentDictionary<string, EntityBundle> Blueprints = new();
    public static readonly ConcurrentDictionary<string, string> BlueprintFailed = new();
    private static readonly ConcurrentDictionary<string, bool> Loading = new();

    private static readonly ConcurrentQueue<(string Title, string Line)> Pending = new();
    private static readonly ConcurrentDictionary<string, string> Texts = new();
    private static int _textCounter;

    private static readonly int SummonVk = PluginKeys.GetVirtualKey("scavSummon", "Keyboard::Numpad1");
    private static readonly int DismissVk = PluginKeys.GetVirtualKey("scavDismiss", "Keyboard::Numpad3");
    private static Timer? _keyTimer;
    private static bool _summonDown, _dismissDown;
    public static int SummonRequests, DismissRequests;

    /// <summary>Queue a plugin notice for display (any thread), titled with the config's Title.</summary>
    public static void Post(string line) => Post(ScavengerConfig.Current.Title, line);

    /// <summary>Queue a line for display (any thread) with the speaker as the notification's title.</summary>
    public static void Post(string? title, string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        title = string.IsNullOrWhiteSpace(title) ? ScavengerConfig.Current.Title : title.Trim();
        Pending.Enqueue((title, line));
        while (Pending.Count > 32 && Pending.TryDequeue(out _)) { }
        Log.Write($"{title} says: {line}");
    }

    public static void Tick()
    {
        _keyTimer ??= new Timer(_ => PollKeys(), null, 0, 50);

        var client = Sessions.Client;
        if (client == null)
            return;
        foreach (var t in ScavengerConfig.Current.ShipTemplates ?? Array.Empty<string>())
        {
            if (t == null || !t.StartsWith("bp:", StringComparison.OrdinalIgnoreCase))
                continue;
            string name = t.Substring(3).Trim();
            if (name.Length == 0 || Blueprints.ContainsKey(name) || BlueprintFailed.ContainsKey(name) || Loading.ContainsKey(name))
                continue;
            var blueprints = client.Get<IBlueprints>();
            if (blueprints == null)
            {
                BlueprintFailed[name] = "IBlueprints service not found on the client session";
                Log.Write(BlueprintFailed[name]);
                return;
            }
            Loading[name] = true;
            KTaskExtensions.SkipWait(LoadAsync(blueprints, name));
        }
    }

    public static bool IsLoading(string name) => Loading.ContainsKey(name);

    private static async KTask LoadAsync(IBlueprints blueprints, string name)
    {
        try
        {
            await KTask.SetLifetime(blueprints);
            Log.Write($"Loading blueprint \"{name}\"...");
            var bp = await blueprints.TryLoadAsync(new BlueprintId(StringId.Get(name)), blueprints);
            if (bp == null)
            {
                BlueprintFailed[name] = $"Blueprint \"{name}\" not found in %APPDATA%\\SpaceEngineers2\\AppData\\Blueprints";
                Log.Write(BlueprintFailed[name]);
                return;
            }
            var grid = await bp.TryLoadGridAsync(blueprints);
            if (grid == null)
            {
                BlueprintFailed[name] = $"Blueprint \"{name}\" failed to load (see game log)";
                Log.Write(BlueprintFailed[name]);
                return;
            }
            Blueprints[name] = grid.Bundle;
            Log.Write($"Blueprint \"{name}\" loaded: {grid.Bundle.Builders.Count} entities, {grid.Bundle.RootBuilders.Length} grid(s).");
        }
        catch (Exception ex)
        {
            BlueprintFailed[name] = $"Blueprint \"{name}\" load failed: {ex.Message}";
            Log.Write($"{BlueprintFailed[name]}\n{ex}");
        }
        finally
        {
            Loading.TryRemove(name, out _);
        }
    }

    public static void FlushMessages()
    {
        var client = Sessions.Client;
        if (client == null || Pending.IsEmpty)
            return;
        var messages = client.Get<IUserMessages>();
        if (messages == null)
        {
            Log.Write("IUserMessages not found on the client session; lines go to the log only.");
            Pending.Clear();
            return;
        }
        while (Pending.TryDequeue(out var item))
        {
            var (title, line) = item;
            messages.DisplayMessage(new UserMessage
            {
                TitleId = Key(title),
                ContentId = Key(line),
                Type = UserMessageType.Game,
                TextTimeout = TimeSpan.FromSeconds(9),
            });
        }
    }

    private static LocKey Key(string text)
    {
        string key = $"HostileScavengers.Text{Interlocked.Increment(ref _textCounter) % 64}";
        Texts[key] = text;
        return new LocKey { TextId = StringId.Get(key) };
    }

    public static bool TryGetText(LocKey key, out string text)
    {
        text = "";
        string? s = key.TextId.String;
        return s != null && s.StartsWith("HostileScavengers.", StringComparison.Ordinal) && Texts.TryGetValue(s, out text!);
    }

    // ---- keys (GetAsyncKeyState, only while the game window is in front) ----
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    private static void PollKeys()
    {
        try
        {
            GetWindowThreadProcessId(GetForegroundWindow(), out uint pid);
            bool focused = pid == (uint)Environment.ProcessId;
            bool s = focused && (GetAsyncKeyState(SummonVk) & 0x8000) != 0;
            bool d = focused && (GetAsyncKeyState(DismissVk) & 0x8000) != 0;
            if (s && !_summonDown) Interlocked.Increment(ref SummonRequests);
            if (d && !_dismissDown) Interlocked.Increment(ref DismissRequests);
            _summonDown = s;
            _dismissDown = d;
        }
        catch { }
    }

    public static void Shutdown()
    {
        _keyTimer?.Dispose();
        _keyTimer = null;
    }
}
