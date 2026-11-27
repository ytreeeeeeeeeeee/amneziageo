using Android.App;
using Android.Content;
using Android.Net;
using Android.OS;
using Android.Service.QuickSettings;
using Android.Widget;
using AmneziaGeo.Android.Engine;
using AmneziaGeo.Android.Ui.Services;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;

namespace AmneziaGeo.Android.Ui;

/// <summary>
/// Shows the AmneziaGeo tunnel in Android Quick Settings.
/// </summary>
[Service(Name = "org.amneziageo.android.VpnTileService", Label = "AmneziaGeo",
    Icon = "@drawable/ic_stat_tunnel", Exported = true, Permission = "android.permission.BIND_QUICK_SETTINGS_TILE")]
[IntentFilter(new[] { ActionQsTile })]
[MetaData("android.service.quicksettings.TOGGLEABLE_TILE", Value = "true")]
public sealed class VpnTileService : TileService
{
    private const string Tag = "AmneziaGeoTile";
    private readonly Handler _main = new(Looper.MainLooper!);
    private VpnBridge.Listener? _listener;
    private int _toggleVersion;

    public override void OnStartListening()
    {
        base.OnStartListening();
        _listener = new VpnBridge.Listener { Handler = OnTunnelEvent };
        VpnBridge.Listen(this, _listener, VpnBridge.ActionEvent);
        AndroidAgentConnection.ConnectionActivityChanged += OnConnectionActivityChanged;
        RefreshTile();
    }

    public override void OnStopListening()
    {
        AndroidAgentConnection.ConnectionActivityChanged -= OnConnectionActivityChanged;
        if (_listener is not null)
        {
            UnregisterReceiver(_listener);
            _listener.Dispose();
            _listener = null;
        }

        base.OnStopListening();
    }

    public override void OnClick()
    {
        if (IsLocked)
        {
            UnlockAndRun(new Java.Lang.Runnable(() => _ = ToggleAsync(!IsActive())));
            return;
        }

        _ = ToggleAsync(!IsActive());
    }

    private async Task ToggleAsync(bool connect)
    {
        var version = ++_toggleVersion;
        var language = string.Empty;
        try
        {
            var prefs = UiPreferences.Load();
            language = prefs.Language;
            if (connect && !LegalTexts.Accepted(prefs))
            {
                ShowMessage(language, "Android_TileSetupRequired");
                return;
            }

            if (connect)
            {
                using var consent = VpnService.Prepare(this);
                if (consent is not null)
                {
                    ShowMessage(language, "Android_TileSetupRequired");
                    return;
                }
            }

            var agent = AndroidAgentConnection.Current ?? new AndroidAgentConnection();
            agent.Start();
            await agent.ReadyAsync();
            if (version != _toggleVersion || (connect && agent.Latest?.Active == true))
            {
                return;
            }

            if (connect && string.IsNullOrEmpty(agent.Latest?.SelectedTarget))
            {
                ShowMessage(language, "Android_TileSetupRequired");
                return;
            }

            var desired = connect ? "connect" : "disconnect";
            var ack = await agent.SetConnectionAsync(desired, allowPermissionPrompt: false);
            if (ack.Ok)
            {
                global::Android.Util.Log.Debug(Tag, $"[FIX] VPN {desired} request accepted from Quick Settings");
            }
            else if (ack != VpnConnectPreparation.Cancelled)
            {
                ShowMessage(language, "Status_Failed");
            }
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Error(Tag, ex.ToString());
            ShowMessage(language, "Status_Failed");
        }
    }

    private void ShowMessage(string language, string key) =>
        Toast.MakeText(Application.Context, Loc.GetIn(language, key), ToastLength.Short)?.Show();

    private void OnTunnelEvent(Intent intent)
    {
        if (intent.HasExtra(VpnBridge.ExtraStage))
        {
            RefreshTile();
        }
    }

    private void OnConnectionActivityChanged() => _main.Post(RefreshTile);

    private bool IsActive() => AndroidAgentConnection.Current?.Latest?.Active
        ?? (VpnBridge.IsRunning(this) && VpnBridge.ReadStage()?.Stage is VpnStage.Connecting or VpnStage.Connected);

    private void RefreshTile()
    {
        if (_listener is not null && QsTile is { } tile)
        {
            var state = IsActive() ? TileState.Active : TileState.Inactive;
            if (tile.State != state)
            {
                tile.State = state;
                tile.UpdateTile();
            }
        }
    }
}
