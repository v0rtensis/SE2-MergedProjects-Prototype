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

namespace SE2WanderingTrader.Game;

/// <summary>
/// Client-side half (engine thread): loads the trader blueprint once, shows the trader's lines as
/// notifications, and reads the summon/dismiss keys.
/// </summary>
internal static class TraderClient
{
    /// <summary>Loaded trader blueprints by name (data only; the server deep-clones one per visit).</summary>
    public static readonly ConcurrentDictionary<string, EntityBundle> Bundles = new();
    /// <summary>Names that failed to load, with the reason.</summary>
    public static readonly ConcurrentDictionary<string, string> Failed = new();
    private static string _loadedSet = "";
    private static readonly ConcurrentDictionary<string, bool> Loading = new();

    /// <summary>All configured names that are still loading (empty = done).</summary>
    public static bool AnyLoading => !Loading.IsEmpty;

    private static string? _lastPicked;

    /// <summary>Random loaded blueprint, or null if none loaded (yet).</summary>
    public static (string Name, EntityBundle Bundle)? PickBundle(Random rng)
    {
        var all = Bundles.ToArray();
        if (all.Length == 0) return null;
        // With more than one ship, never send the same one twice in a row.
        var choices = all.Length > 1 ? all.Where(kv => kv.Key != _lastPicked).ToArray() : all;
        var kv = choices[rng.Next(choices.Length)];
        _lastPicked = kv.Key;
        return (kv.Key, kv.Value);
    }

    /// <summary>Why nothing could be loaded (for the player), or null.</summary>
    public static string? BundleError =>
        Bundles.IsEmpty && Loading.IsEmpty && !Failed.IsEmpty ? string.Join("; ", Failed.Values) : null;

    private static readonly ConcurrentQueue<string> Pending = new();
    private static readonly ConcurrentDictionary<string, string> Texts = new();
    private static int _textCounter;

    private static readonly int SummonVk = PluginKeys.GetVirtualKey("traderSummon", "Keyboard::Numpad7");
    private static readonly int DismissVk = PluginKeys.GetVirtualKey("traderDismiss", "Keyboard::Numpad8");
    private static Timer? _keyTimer;
    private static bool _summonDown, _dismissDown;
    public static int SummonRequests, DismissRequests;

    /// <summary>Queue a trader line for display (any thread).</summary>
    public static void Post(string line)
    {
        if (!string.IsNullOrWhiteSpace(line))
            Pending.Enqueue(line);
        // If the Messages feature is off nothing drains the queue; keep it small.
        while (Pending.Count > 32 && Pending.TryDequeue(out _)) { }
        Log.Write($"Trader says: {line}");
    }

    public static void Tick()
    {
        _keyTimer ??= new Timer(_ => PollKeys(), null, 0, 50);

        var client = Sessions.Client;
        if (client == null)
            return;
        var cfg = TraderConfig.Current;
        if (!cfg.Enabled)
            return;
        var names = cfg.AllBlueprintNames();
        string set = string.Join("|", names);
        if (set != _loadedSet)
        {
            // Config changed: drop blueprints no longer listed, forget failures so they retry.
            foreach (var k in Bundles.Keys)
                if (!names.Contains(k)) Bundles.TryRemove(k, out _);
            Failed.Clear();
            _loadedSet = set;
            Log.Write($"Trader blueprints: {string.Join(", ", names.Select(n => $"\"{n}\""))}.");
        }
        foreach (var name in names)
        {
            if (Bundles.ContainsKey(name) || Failed.ContainsKey(name) || Loading.ContainsKey(name))
                continue;
            var blueprints = client.Get<IBlueprints>();
            if (blueprints == null)
            {
                Failed[name] = "IBlueprints service not found on the client session";
                Log.Write(Failed[name]);
                return;
            }
            Loading[name] = true;
            KTaskExtensions.SkipWait(LoadAsync(blueprints, name));
        }
    }

    private static async KTask LoadAsync(IBlueprints blueprints, string name)
    {
        try
        {
            await KTask.SetLifetime(blueprints);
            Log.Write($"Loading blueprint \"{name}\"...");
            var bp = await blueprints.TryLoadAsync(new BlueprintId(StringId.Get(name)), blueprints);
            if (bp == null)
            {
                Failed[name] = $"Blueprint \"{name}\" not found in %APPDATA%\\SpaceEngineers2\\AppData\\Blueprints";
                Log.Write(Failed[name]);
                return;
            }
            var grid = await bp.TryLoadGridAsync(blueprints);
            if (grid == null)
            {
                Failed[name] = $"Blueprint \"{name}\" failed to load (see game log)";
                Log.Write(Failed[name]);
                return;
            }
            Bundles[name] = grid.Bundle;
            Log.Write($"Blueprint \"{name}\" loaded: {grid.Bundle.Builders.Count} entities, {grid.Bundle.RootBuilders.Length} grid(s).");
        }
        catch (Exception ex)
        {
            Failed[name] = $"Blueprint \"{name}\" load failed: {ex.Message}";
            Log.Write($"{Failed[name]}\n{ex}");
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
            Log.Write("IUserMessages not found on the client session; trader lines go to the log only.");
            Pending.Clear();
            return;
        }
        while (Pending.TryDequeue(out var line))
        {
            var msg = new UserMessage
            {
                TitleId = Key("Wandering Trader"),
                ContentId = Key(line),
                Type = UserMessageType.Game,
                TextTimeout = TimeSpan.FromSeconds(9),
            };
            messages.DisplayMessage(msg);
        }
    }

    /// <summary>A localisation key whose text is <paramref name="text"/> (answered by the GetText hook).</summary>
    private static LocKey Key(string text)
    {
        string key = $"WanderingTrader.Text{Interlocked.Increment(ref _textCounter) % 64}";
        Texts[key] = text;
        return new LocKey { TextId = StringId.Get(key) };
    }

    public static bool TryGetText(LocKey key, out string text)
    {
        text = "";
        string? s = key.TextId.String;
        return s != null && s.StartsWith("WanderingTrader.", StringComparison.Ordinal) && Texts.TryGetValue(s, out text!);
    }

    public static void Shutdown()
    {
        _keyTimer?.Dispose();
        _keyTimer = null;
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
}
