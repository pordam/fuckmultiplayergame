using System.Threading.Tasks;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using Unity.Services.Vivox;
using UnityEngine;
using UnityEngine.UIElements;

/// <summary>
/// Coordinates lobby flow between UI, Relay, and NetworkManager.
/// </summary>
public class LobbyController : MonoBehaviour
{
    private LobbyUI _ui;
    private RelayManager _relay;

    private async void Start()
    {
        _ui = FindFirstObjectByType<LobbyUI>();
        _relay = FindFirstObjectByType<RelayManager>();

        // Wire UI and NGO events immediately — Quit works from frame 1.
        _ui.HostClicked += OnHost;
        _ui.JoinClicked += OnJoin;
        _ui.LeaveClicked += OnLeave;
        _ui.StartClicked += OnStart;
        _ui.QuitClicked += () => Application.Quit();
        _ui.ShuffleClicked += OnShuffle;
        _ui.SwitchTeamClicked += OnSwitchTeam;

        GameManager.OnGameStarted += OnGameStarted;
        GameManager.OnGameReturned += OnGameReturned;
        NetworkManager.Singleton.OnTransportFailure += OnTransportFailure;

        // SCENE-RELOAD SAFE: after a match's return-to-lobby reload, the
        // NetworkManager is ALREADY listening (host session survives) — skip
        // the local-host start entirely and just show the hosting state.
        if (NetworkManager.Singleton.IsListening)
        {
            Debug.Log("[Lobby] Scene reloaded mid-session — keeping the live host session.");

            // CURSOR UNLOCK: at the horn the cursor was still locked from
            // gameplay — the reload path has no OnGameReturned to free it, so
            // the lobby appeared with an invisible, screen-center-locked
            // cursor and clicking was impossible. Free it here, in the only
            // code that runs on the reloaded lobby.
            UnityEngine.Cursor.lockState = CursorLockMode.None;
            UnityEngine.Cursor.visible = true;

            var relay = _relay;
            _ui.SetHosting(relay != null && relay.IsHosting
                ? relay.CurrentJoinCode
                : "local host (session kept)");
            return;
        }

        // Start local host first — P1 spawns instantly without waiting for Unity Services.
        StartLocalHost();

        // Init Unity Services (auth + Vivox) in the background.
        await _relay.InitializeAsync();
    }

    private void OnDestroy()
    {
        GameManager.OnGameStarted -= OnGameStarted;
        GameManager.OnGameReturned -= OnGameReturned;
        if (NetworkManager.Singleton != null)
            NetworkManager.Singleton.OnTransportFailure -= OnTransportFailure;
    }

    private void Update()
    {
        // KEYBOARD LOBBY FALLBACK: UITK buttons proved unreliable across
        // lobby re-shows (input routing breaks after the match→lobby cycle
        // regardless of tree rebuild/rebind strategies). The critical action
        // — starting the match — gets a UI-independent path: the HOST presses
        // ENTER while in the lobby. Input.GetKey is untouched by panels,
        // raycasts, overlays, and event-system state.
        var gm = GameManager.Instance;
        var nm = NetworkManager.Singleton;
        if (gm == null || nm == null || !nm.IsServer) return;
        if (gm.CurrentState.Value != GameState.Lobby) return;
        if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))
        {
            Debug.Log("[Lobby] ENTER pressed — starting match (keyboard fallback).");
            OnStart();
        }
    }

    private void LateUpdate()
    {
        // TEAM ROSTER REFRESH: pull the synced roster struct into the lobby
        // labels. Cheap string-compare prevents TMP churn; runs on every
        // machine so all players see the same rosters.
        var teams = TeamManager.Instance;
        if (teams == null || _ui == null) return;

        teams.GetRosterStrings(out string red, out string blue);
        if (red == _lastRed && blue == _lastBlue) return;
        _lastRed = red; _lastBlue = blue;

        var nm = NetworkManager.Singleton;
        string me = nm != null ? $"P{nm.LocalClientId + 1}" : "";
        _ui.UpdateTeamRosters(red, blue, me);
    }

    private string _lastRed, _lastBlue;

    private async void OnHost()
    {
        if (_relay.IsHosting)
        {
            // Already on Relay — leave it and drop back to local solo host.
            await _relay.LeaveAsync();
            await WaitForShutdown();
            StartLocalHost();
            _ui.SetIdle();
        }
        else
        {
            // Leave local host, create a Relay session for others to join.
            NetworkManager.Singleton.Shutdown();
            await WaitForShutdown();
            try
            {
                string joinCode = await _relay.StartHostAsync();
                _ui.SetHosting(joinCode);
            }
            catch (System.Exception e)
            {
                Debug.LogError($"Host failed: {e.Message}");
                StartLocalHost();
                _ui.SetIdle();
            }
        }
    }

    private async void OnJoin()
    {
        // Leave local host, then join someone else's Relay session.
        NetworkManager.Singleton.Shutdown();
        await WaitForShutdown();
        try
        {
            await _relay.JoinAsync(_ui.JoinCode);
            _ui.SetClient();
        }
        catch (System.Exception e)
        {
            Debug.LogError($"Join failed: {e.Message}");
            StartLocalHost();
            _ui.SetIdle();
        }
    }

    private async void OnLeave()
    {
        // Leave Relay client session, return to solo local host.
        await _relay.LeaveAsync();
        await WaitForShutdown();
        StartLocalHost();
        _ui.SetIdle();
    }

    // If the relay transport dies (e.g. network drop), recover gracefully.
    private async void OnTransportFailure()
    {
        Debug.LogWarning("[LobbyController] Transport failure — returning to local host.");

        // Clean up voice before the network session fully collapses.
        try { await VivoxService.Instance.LeaveAllChannelsAsync(); }
        catch (System.Exception e) { Debug.LogWarning($"[LobbyController] Vivox leave failed: {e.Message}"); }

        _relay.ResetIsHosting();
        await WaitForShutdown();
        StartLocalHost();
        _ui.SetIdle();
    }

    // Yield until NGO has fully completed its deferred shutdown.
    private static async Task WaitForShutdown()
    {
        var nm = NetworkManager.Singleton;
        float timer = 0f;
        while ((nm.ShutdownInProgress || nm.IsListening) && timer < 5f)
        {
            await Task.Yield();
            timer += Time.deltaTime;
        }
    }

    private void OnStart()
    {
        // NetworkManager is always running (local or Relay) — just start the game.
        GameManager.Instance.StartGameRpc();
    }

    // ---------------- TEAMS (shuffle / switch) ----------------

    private void OnShuffle()
    {
        var teams = GetUsableTeamManager();
        if (teams == null) return;
        teams.ServerShuffleTeams();
        // ServerShuffleTeams no-ops on clients — clients' Shuffle button is
        // hidden (host-only) via SetHosting/SetClient panel states.
    }

    private void OnSwitchTeam()
    {
        var teams = GetUsableTeamManager();
        if (teams == null) return;
        teams.RequestSwitchTeamServerRpc();
    }

    /// <summary>RPC-INVOCATION GUARD: ServerRpcs throw
    /// "Rpc methods can only be invoked after starting the NetworkManager!"
    /// when clicked during the host/join transition (Shutdown, Relay alloc
    /// and StartHost are ASYNC - the lobby UI stays interactive while the
    /// session is still down). Also prefers the TeamManager singleton over
    /// FindFirstObjectByType, which can return a stale instance from a
    /// previous (already shut down) session after a scene reload.
    /// Shows a friendly warning instead of the exception.</summary>
    private TeamManager GetUsableTeamManager()
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || !nm.IsListening)
        {
            Debug.LogWarning("[Lobby] Team action ignored - no active network session yet (host/join still starting). Try again in a moment.");
            return null;
        }
        var teams = TeamManager.Instance;
        if (teams == null || !teams.IsSpawned)
        {
            Debug.LogWarning("[Lobby] Team action ignored - TeamManager not spawned yet (session still synchronizing). Try again in a moment.");
            return null;
        }
        return teams;
    }

    private void OnGameStarted()
    {
        // Hide the lobby WITHOUT disabling the GameObject — disabling tears
        // down the UIDocument tree and orphans the button bindings (the
        // dead-buttons-after-match bug). SetVisible toggles display style.
        _ui.SetVisible(false);

        // Hide team selection UI during the match (locked once game starts).
        _ui.SetTeamUIVisible(false);

        // SHOW the match HUD document(s) — their full-screen root ("hud-root")
        // sits on top of the panel; it must be active only during play.
        SetHudDocuments(true);
    }

    /// <summary>Match ended (GameManager flipped back to Lobby): re-show the
    /// lobby UI so the host can Start again, and free the cursor. Role-correct:
    /// clients get their client UI, the host gets the host UI.</summary>
    private void OnGameReturned()
    {
        _ui.SetVisible(true);
        var nm = NetworkManager.Singleton;
        if (nm != null && nm.IsServer)
            _ui.SetHosting(_relay != null && _relay.IsHosting ? _relay.CurrentJoinCode : "local host (session kept)");
        else
            _ui.SetClient();

        // Team selection unlocks in the lobby.
        _ui.SetTeamUIVisible(true);

        UnityEngine.Cursor.lockState = CursorLockMode.None;
        UnityEngine.Cursor.visible = true;

        // HIDE the match HUD document(s) — CRITICAL: their full-screen root
        // ("hud-root") sits ON TOP of the lobby panel after the match and eats
        // every click (probe: PANEL DOWN target=hud-root, lobby silent). The
        // HUD is enabled at match start and must be disabled at match end.
        SetHudDocuments(false);
    }

    /// <summary>Enables/disables every UIDocument that CONTAINS an element
    /// named "hud-root" (the match HUD overlay). Note: hud-root is a CHILD
    /// inside the UXML tree — the UIDocument's auto-generated rootVisualElement
    /// has no name, so we must query descendants with Q(), not compare the
    /// root's name (that was why the first version of this fix never matched).
    /// Full-screen overlays left active after the match bury the lobby and
    /// swallow all pointer input.</summary>
    private void SetHudDocuments(bool show)
    {
        foreach (var doc in FindObjectsByType<UIDocument>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            // Skip the lobby and pause documents themselves.
            if (doc.gameObject == _ui.gameObject) continue;
            if (doc.GetComponent<PauseUI>() != null) continue;

            var root = doc.rootVisualElement;
            if (root == null) continue;

            // Does this document's tree CONTAIN a "hud-root" element?
            var hudRoot = root.Q("hud-root");
            if (hudRoot == null) continue;

            if (doc.enabled != show)
            {
                doc.enabled = show;
                Debug.Log($"[Lobby] HUD document '{doc.name}' {(show ? "shown" : "hidden")} (match phase).", doc);
            }

            // Belt-and-braces: also make the overlay inert while hidden.
            if (!show)
            {
                hudRoot.style.display = DisplayStyle.None;
                hudRoot.pickingMode = PickingMode.Ignore;
            }
            else
            {
                hudRoot.style.display = DisplayStyle.Flex;
                hudRoot.pickingMode = PickingMode.Position;
            }
        }
    }

    // Use port 0 for local-only sessions so the OS picks a free port.
    private void StartLocalHost()
    {
        var transport = NetworkManager.Singleton.GetComponent<UnityTransport>();
        if (transport != null)
            transport.SetConnectionData("127.0.0.1", 0);
        NetworkManager.Singleton.StartHost();
    }
}
