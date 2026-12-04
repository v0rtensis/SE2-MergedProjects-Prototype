using Keen.VRage.Core;
using Keen.VRage.Core.Plugins;
using Keen.VRage.Library.Utils;
using SE2Core;

namespace SE2MergedProjects;

/// <summary>
/// SE2 prototype: MergedProjects - every current prototype in one plugin.
///
///   HostileScavengers v0.1.0  raids by a scavenger ship with a boarding crew (Game\HostileScavengers, HostileScavengers\)
///   LootAll           v0.2.0  Loot all / Deposit all buttons and Shift+F quick loot (Game\LootAll)
///   WanderingTrader   v0.1.0  a trade ship that visits, circles, trades and leaves (Game\WanderingTrader, WanderingTrader\)
///
/// Each prototype keeps its own namespace, features, config file and hooks. Feature.InstallAll finds
/// every [FeatureDeclarations] class in this assembly, so all three install through one Harmony
/// instance and each feature still switches on or off on its own. This entry point only runs their
/// 1 Hz ticks and shutdowns.
///
/// Layout (keeps game updates cheap - see the skill's "Surviving game updates"):
///   Game\      the ONLY code that touches the game (one subfolder per prototype).
///   *\*.cs     each prototype's own logic, on plain data. No Keen.* namespaces except math.
///   SE2Core\   shared core, vendored from the skill (log, sessions, features, compat). Don't edit.
///
/// Load: SpaceEngineers2.exe "-plugins:C:\path\to\SE2MergedProjects.dll"
/// Log:  %APPDATA%\SpaceEngineers2\MergedProjects\MergedProjects*.log
/// </summary>
public class MergedProjectsPlugin : IPlugin, IDisposable
{
    private readonly Timer _timer;
    private bool _installed;
    private int _tickQueued;
    private volatile bool _disposed;

    public MergedProjectsPlugin(PluginHost host)
    {
        // Keep the constructor tiny. The game relaunches itself once at startup, so this runs in
        // a bootstrapper process too, long before the engine or Avalonia exist. Never patch,
        // bind ports or touch game/Avalonia types here.
        Log.Init("MergedProjects");
        Log.Write("Plugin loaded (HostileScavengers 0.1.0, LootAll 0.2.0, WanderingTrader 0.1.0).");
        _timer = new Timer(_ => Pump(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1));
    }

    private void Pump()
    {
        try
        {
            // Only the process that brings up the engine gets past this check.
            if (!_disposed && VRageCore.HasValue)
            {
                if (!_installed)
                {
                    _installed = true;
                    // Declares every feature of all three prototypes, checks all their game hooks and
                    // members exist, then patches only complete features. One ON/OFF line per feature.
                    try { Feature.InstallAll(new HarmonyLib.Harmony("se2.mergedprojects")); }
                    catch (Exception ex) { Log.Write($"Install failed: {ex}"); }
                }

                // Game state is only safe to touch on the engine thread: queue a 1 Hz tick there.
                if (Interlocked.CompareExchange(ref _tickQueued, 1, 0) == 0)
                {
                    Singleton<VRageCore>.Instance.UpdateQueue.Enqueue(() =>
                    {
                        Interlocked.Exchange(ref _tickQueued, 0);
                        if (_disposed)
                            return;
                        try { Sessions.Refresh(); }
                        catch (Exception ex) { Log.Write($"Session refresh failed: {ex.Message}"); }
                        // Separate try blocks: one prototype failing must not stop the others' ticks.
                        try { global::SE2HostileScavengers.Game.Hooks.Tick(); }
                        catch (Exception ex) { Log.Write($"HostileScavengers tick failed: {ex.Message}"); }
                        try { global::SE2LootAll.Game.Hooks.Tick(); }
                        catch (Exception ex) { Log.Write($"LootAll tick failed: {ex.Message}"); }
                        try { global::SE2WanderingTrader.Game.Hooks.Tick(); }
                        catch (Exception ex) { Log.Write($"WanderingTrader tick failed: {ex.Message}"); }
                    });
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write($"Pump error: {ex.Message}");
        }
        Log.Flush();
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
        // Only in the process that installed the features: in the bootstrapper these classes were
        // never touched, and calling them would run their static initializers (key lookups) there.
        if (_installed)
        {
            try { global::SE2HostileScavengers.Game.ScavClient.Shutdown(); } catch { }
            try { global::SE2WanderingTrader.Game.TraderClient.Shutdown(); } catch { }
        }
        Log.Close();
    }
}
