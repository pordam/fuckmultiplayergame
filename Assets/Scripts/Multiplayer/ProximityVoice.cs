using System;
using Unity.Netcode;
using Unity.Services.Vivox;
using UnityEngine;

/// <summary>
/// Manages Vivox 3D positional voice chat per player instance.
/// </summary>
public class ProximityVoice : NetworkBehaviour
{
    // Silence beyond this distance (metres). Channel3DProperties requires int.
    [SerializeField] private int _audibleDistance = 32;

    // Full volume within this distance.
    [SerializeField] private int _conversationalDistance = 8;

    // Optional — assign a child SpriteRenderer named "SpeakerIcon" in the prefab.
    [SerializeField] private SpriteRenderer _speakerIcon;

    // Synced to all clients so each can show/hide the icon above remote players.
    public NetworkVariable<bool> IsSpeaking = new NetworkVariable<bool>(
        false,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Owner);

    private bool _inChannel;
    private string _channelName;

    private bool _joinAttempted;

    public override void OnNetworkSpawn()
    {
        // All clients: find the icon child and subscribe to the speaking variable.
        if (_speakerIcon == null)
        {
            var child = transform.Find("SpeakerIcon");
            if (child != null) _speakerIcon = child.GetComponent<SpriteRenderer>();
        }
        if (_speakerIcon != null) _speakerIcon.enabled = false;

        IsSpeaking.OnValueChanged += OnSpeakingChanged;

        if (!IsOwner) return;

        // NETCODE: multiple player spawns in one session (host transition: local
        // host -> Relay host re-spawns the player) used to fire CONCURRENT Vivox
        // logins/channel joins — the SDK's message pump dead-locks on that
        // ("LoginSession: Invalid State") and froze the game at spawn.
        // One join attempt per player object, and skip entirely while a join is
        // already in flight anywhere.
        if (_joinAttempted || ProximityVoice.JoinInFlight) return;
        _joinAttempted = true;
        ProximityVoice.JoinInFlight = true;
        JoinVoiceChannelAsync();
    }

    // Static so ALL ProximityVoice instances (old + new player objects) share it.
    internal static bool JoinInFlight;

    public override void OnNetworkDespawn()
    {
        IsSpeaking.OnValueChanged -= OnSpeakingChanged;

        if (!IsOwner) return;

        if (_inChannel)
            LeaveChannelAsync();
    }

    private void OnSpeakingChanged(bool previous, bool current)
    {
        if (_speakerIcon != null) _speakerIcon.enabled = current;
    }

    private async void JoinVoiceChannelAsync()
    {
        var relay = FindFirstObjectByType<RelayManager>();

        // Solo local host has no join code — skip voice.
        if (relay == null || string.IsNullOrEmpty(relay.CurrentJoinCode))
        {
            Debug.Log("[ProximityVoice] No Relay session — voice skipped for solo play.");
            ProximityVoice.JoinInFlight = false;
            return;
        }

        // NETCODE: never fire a channel join while the Vivox login itself is still
        // settling (RelayManager.InitializeAsync runs in parallel with the early
        // player spawn). Poll briefly instead of racing it.
        for (int i = 0; i < 50 && VivoxService.Instance.IsLoggedIn == false; i++)
            await System.Threading.Tasks.Task.Delay(100);

        if (!VivoxService.Instance.IsLoggedIn)
        {
            Debug.LogWarning("[ProximityVoice] Vivox login never settled — voice skipped this spawn.");
            ProximityVoice.JoinInFlight = false;
            return;
        }

        // Vivox channel names: alphanumeric only. Prefix "s" so the name never starts with a digit.
        _channelName = "s" + relay.CurrentJoinCode.Replace("-", "").ToLowerInvariant();

        // ALREADY-IN-CHANNEL SHORT-CIRCUIT: a respawn (shuffle/team switch)
        // fires OnNetworkSpawn while the session is still in the channel. The
        // SDK logs the "already active" exception through its own internal
        // logger even when the call otherwise resolves — the only way to keep
        // the console clean is to never issue the redundant join. Check the
        // SDK's live channel list first: if our channel is there, adopt it.
        if (VivoxService.Instance.ActiveChannels.ContainsKey(_channelName))
        {
            _inChannel = true;
            Debug.Log($"[ProximityVoice] Channel '{_channelName}' already active — adopted existing session (no re-join).");
            ProximityVoice.JoinInFlight = false;
            return;
        }

        // SERIALIZE leave-before-join: the team-switch/shuffle respawn spawns a
        // new player object while the OLD object's OnNetworkDespawn leave is
        // still in flight (async). Vivox rejects a join while the channel is
        // mid-leave ("already an active channel with the same name"). An
        // explicit leave here is a cheap no-op when not in a channel and
        // guarantees the join starts from a clean state.
        try { await VivoxService.Instance.LeaveAllChannelsAsync(); }
        catch (Exception e) { Debug.LogWarning($"[ProximityVoice] Pre-join leave failed (continuing): {e.Message}"); }

        try
        {
            await VivoxService.Instance.JoinPositionalChannelAsync(
                _channelName,
                ChatCapability.AudioOnly,
                new Channel3DProperties(
                    _audibleDistance,
                    _conversationalDistance,
                    1f,
                    AudioFadeModel.InverseByDistance));

            _inChannel = true;
            Debug.Log($"[ProximityVoice] Joined channel '{_channelName}'");
        }
        catch (Exception e) when (e.Message.Contains("already an active channel"))
        {
            // IDEMPOTENT JOIN: we're already in the target channel (leave lost
            // the race after all) — adopt it instead of failing. Voice keeps
            // working; Set3DPosition updates resume.
            _inChannel = true;
            Debug.Log($"[ProximityVoice] Channel '{_channelName}' already active — adopted existing session.");
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[ProximityVoice] Channel join failed: {e.Message}");
        }
        finally
        {
            ProximityVoice.JoinInFlight = false;
        }
    }

    private async void LeaveChannelAsync()
    {
        _inChannel = false;
        try { await VivoxService.Instance.LeaveAllChannelsAsync(); }
        catch (Exception e) { Debug.LogWarning($"[ProximityVoice] Leave failed: {e.Message}"); }
    }

    private void Update()
    {
        if (!IsOwner || !_inChannel) return;

        VivoxService.Instance.Set3DPosition(
            transform.position,
            transform.position,
            transform.forward,
            transform.up,
            _channelName,
            false);

        // Poll own speech detection and sync to all clients via NetworkVariable.
        PollSpeaking();
    }

    private void PollSpeaking()
    {
        bool speaking = false;

        try
        {
            if (VivoxService.Instance.ActiveChannels.TryGetValue(_channelName, out var participants))
            {
                foreach (var p in participants)
                {
                    if (p.IsSelf) { speaking = p.SpeechDetected; break; }
                }
            }
        }
        catch (Exception) { /* channel not ready yet */ }

        if (IsSpeaking.Value != speaking)
            IsSpeaking.Value = speaking;
    }
}
