using Unity.Netcode;
using UnityEngine;
using UnityEngine.SceneManagement;

public enum MatchPhase { Waiting, Playing, Ended }

/// <summary>
/// SERVER-authoritative match clock + team scores, synced to all clients.
///
/// TEAMS (q3a): even spawn/player slots = Team A, odd = Team B.
/// Derived from the spawn index PlayerColour already stores — no new UI.
///
/// WIN (q4): most food in goals at the end of the 3-minute round wins.
/// Scores reset at round start. The host presses Start (existing flow) —
/// the round begins then, ends 3 minutes later, then scores reset and the
/// next host-Start begins a fresh round.
/// </summary>
public class MatchManager : NetworkBehaviour
{
    public static MatchManager Instance { get; private set; }

    [Header("Round")]
    [Tooltip("Round length in seconds.")]
    public int roundSeconds = 180;

    /// <summary>0 = Waiting (pre-start lobby), 1 = Playing, 2 = Ended.</summary>
    public NetworkVariable<MatchPhase> Phase = new NetworkVariable<MatchPhase>(
        MatchPhase.Waiting, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

    /// <summary>Seconds remaining, synced (server writes each second).</summary>
    public NetworkVariable<int> TimeLeft = new NetworkVariable<int>(
        180, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

    public NetworkVariable<int> ScoreA = new NetworkVariable<int>(0,
        NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    public NetworkVariable<int> ScoreB = new NetworkVariable<int>(0,
        NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

    public NetworkVariable<int> WinnerTeam = new NetworkVariable<int>(-1,
        NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server); // -1 none/draw

    private float _nextTick;
    private bool _tickParity;

    private void Awake()
    {
        // DUPLICATE DETECTIVE: two MatchManagers in the scene = the server's
        // Update resets one, the HUD reads the other (Instance = last Awake
        // wins) — scores/timer appear to "never reset". Expose it instantly.
        if (Instance != null && Instance != this)
            Debug.LogError($"[Match] DUPLICATE MatchManager detected! Old={Instance.GetInstanceID()} New={GetInstanceID()} on '{name}'. DELETE one from the scene!", this);
        Instance = this;
    }

    public override void OnNetworkSpawn()
    {
        if (IsServer)
        {
            ScoreA.Value = 0;
            ScoreB.Value = 0;
            WinnerTeam.Value = -1;
            TimeLeft.Value = roundSeconds;
            Phase.Value = MatchPhase.Waiting;
        }

        // RETURN-TO-LOBBY RESET: after the winner banner, GameManager flips back
        // to Lobby — MatchManager must return to Waiting too, or Phase stays
        // Ended forever and the next Start never mirrors a new round (the
        // "doesn't return to the lobby" bug).
        GameManager.OnGameReturned += OnGameReturnedReset;
    }

    private void OnGameReturnedReset()
    {
        // IDEMPOTENCE GUARD: the flip can be observed multiple times (network
        // variable callbacks on both machines + stray clicks) — each extra pass
        // re-teleported everyone. Only the server's FIRST pass does the reset.
        if (!IsServer || Phase.Value == MatchPhase.Waiting) return;
        Phase.Value = MatchPhase.Waiting;
        ScoreA.Value = 0;
        ScoreB.Value = 0;
        WinnerTeam.Value = -1;
        TimeLeft.Value = roundSeconds;

        // Reset every food item's stamp — a new round starts unclaimed.
        foreach (var f in FindObjectsByType<FoodItem>(FindObjectsSortMode.None))
            f.StoredByTeam.Value = -1;

        // WORLD RESET: despawn dynamically-spawned food (FoodSpawner products)
        // so the spawners rebuild fresh stock. Scene-placed food items stay
        // (they're scene NetworkObjects — they just get their stamps cleared).
        foreach (var f in FindObjectsByType<FoodItem>(FindObjectsSortMode.None))
        {
            var no = f.GetComponent<NetworkObject>();
            if (no != null && no.IsSpawned && no.IsSceneObject == false)
                no.Despawn();
        }

        // CAT RESET: return the cat to its original scene position and state.
        var cat = FindFirstObjectByType<CatAI>();
        if (cat != null)
            cat.ServerResetToHome();

        // WORLD RESET: teleport all players back to their spawn points. The
        // teleport MUST run on each OWNING machine (targeted ClientRpc): player
        // transforms are client-authoritative, so a server-side write on a
        // puppet is overwritten by the owner's next broadcast — a position
        // tug-of-war that desyncs and freezes the owning client.
        var spawnManager = FindFirstObjectByType<PlayerSpawnManager>();
        var spawnPoints = spawnManager != null ? spawnManager.GetSpawnPoints() : null;
        if (spawnPoints == null || spawnPoints.Length == 0)
        {
            Debug.LogWarning("[Match] No spawn points found — skipping player teleport.");
            Debug.Log("[Match] Back in lobby — state reset, waiting for Start.");
            return;
        }

        int index = 0;
        var sorted = new System.Collections.Generic.List<ulong>(NetworkManager.Singleton.ConnectedClientsIds);
        sorted.Sort();
        foreach (var clientId in sorted)
        {
            if (index >= spawnPoints.Length) break;
            NetworkObject po = null;
            foreach (var c in NetworkManager.Singleton.ConnectedClientsList)
                if (c.ClientId == clientId) { po = c.PlayerObject; break; }
            if (po == null) { index++; continue; }

            Vector3 pos = spawnPoints[index].position + Vector3.up * 0.3f;
            var rpcParams = new ClientRpcParams
            {
                Send = new ClientRpcSendParams { TargetClientIds = new[] { clientId } }
            };
            TeleportLocalPlayerClientRpc(pos, rpcParams);
            index++;
        }

        Debug.Log("[Match] Back in lobby — state reset, players returned to spawns, waiting for Start.");
    }

    /// <summary>Runs ON THE TELEPORTED PLAYER'S MACHINE (owner-auth transforms):
    /// moves their OWN body to the lobby spawn point. Server-side puppet writes
    /// were overwritten by the owner's broadcasts (kinematic warnings + tug-of-
    /// war freeze with >1 player).</summary>
    [ClientRpc]
    private void TeleportLocalPlayerClientRpc(Vector3 pos, ClientRpcParams rpcParams = default)
    {
        var nm = NetworkManager.Singleton;
        var player = nm != null && nm.LocalClient != null ? nm.LocalClient.PlayerObject : null;
        if (player == null) return;

        var rb = player.GetComponent<Rigidbody>();
        if (rb != null && !rb.isKinematic)
        {
            rb.position = pos;
            rb.linearVelocity = Vector3.zero;
        }
        player.transform.position = pos;
        Debug.Log($"[Match] {player.name} teleported to lobby spawn.");
    }

    private void OnDestroy()
    {
        GameManager.OnGameReturned -= OnGameReturnedReset;
    }

    private void Update()
    {
        if (!IsServer) return;

        if (Phase.Value == MatchPhase.Waiting)
        {
            // The existing Start button (GameManager.StartGameRpc) still drives
            // the match start — mirror its state here.
            if (GameManager.Instance != null && GameManager.Instance.CurrentState.Value == GameState.Playing)
            {
                Phase.Value = MatchPhase.Playing;
                ScoreA.Value = 0;
                ScoreB.Value = 0;
                WinnerTeam.Value = -1;
                TimeLeft.Value = roundSeconds;
                _nextTick = Time.time + 1f;

                // Reset every food item's owner stamp — a new round starts with
                // no team owning anything (stamps re-earn by storing in goals).
                foreach (var f in FindObjectsByType<FoodItem>(FindObjectsSortMode.None))
                    f.StoredByTeam.Value = -1;

                Debug.Log("[Match] Round started — 3:00");
            }
            return;
        }

        if (Phase.Value != MatchPhase.Playing) return;

        if (Time.time >= _nextTick)
        {
            _nextTick = Time.time + 0.5f; // half-second cadence — tally latency matters for game feel

            // Clock decrements on EVERY OTHER tick (0.5s cadence × 2 = 1s real
            // time); the stamp tally runs on every tick for low HUD latency.
            _tickParity = !_tickParity;
            if (_tickParity)
                TimeLeft.Value = Mathf.Max(0, TimeLeft.Value - 1);

            // TALLY (q1b/q3a): count owner stamps, not live zone contents. Each
            // food item's StoredByTeam stamp moves when it's re-stored in the
            // other goal — the HUD reflects possession live, the horn freezes it.
            int a = 0, b = 0;
            foreach (var f in FindObjectsByType<FoodItem>(FindObjectsSortMode.None))
            {
                if (f.StoredByTeam.Value == 0) a++;
                else if (f.StoredByTeam.Value == 1) b++;
            }
        if (a != ScoreA.Value) ScoreA.Value = a;
        if (b != ScoreB.Value) ScoreB.Value = b;

#if UNITY_EDITOR
        // RESET-TRACE: proves which instance is ticking and what values it holds.
        if (Time.frameCount % 120 == 0)
            Debug.Log($"[Match] tick: {name} id={GetInstanceID()} A={ScoreA.Value} B={ScoreB.Value} T={TimeLeft.Value} phase={Phase.Value}", this);
#endif

            if (TimeLeft.Value <= 0)
            {
                EndRound();
            }
        }
    }

    private void EndRound()
    {
        Phase.Value = MatchPhase.Ended;

        // FINAL TALLY (q1b): score = food owned via stamps AT THE HORN. Food
        // loose on the floor with no stamp counts for nobody (q4).
        int a = 0, b = 0;
        foreach (var f in FindObjectsByType<FoodItem>(FindObjectsSortMode.None))
        {
            if (f.StoredByTeam.Value == 0) a++;
            else if (f.StoredByTeam.Value == 1) b++;
        }
        ScoreA.Value = a;
        ScoreB.Value = b;

        WinnerTeam.Value = a > b ? 0
                         : b > a ? 1
                         : -1; // draw
        Debug.Log($"[Match] Round ended — Red {a} : Blue {b} — winner: {(WinnerTeam.Value < 0 ? "draw" : (WinnerTeam.Value == 0 ? "RED" : "BLUE"))}");

        // RETURN TO LOBBY: hold the winner banner for a few seconds, then flip
        // GameManager back to Lobby (re-shows the lobby UI, unlocks cursor,
        // freezes the cat). Scores reset when the next round starts.
        if (IsServer)
        {
            CancelInvoke(nameof(ReturnToLobbyNow));
            Invoke(nameof(ReturnToLobbyNow), returnToLobbyDelay);
        }
    }

    [Header("Return to lobby")]
    [Tooltip("Seconds the winner banner stays up before returning to the lobby.")]
    public float returnToLobbyDelay = 5f;

    private void ReturnToLobbyNow()
    {
        // SOFT RESET (final architecture): a networked scene reload worked
        // solo but froze with >1 client (NGO scene-sync handshake + despawn/
        // respawn races + Vivox re-join conflicts). The soft flip failed
        // originally only because of four separate bugs — dead buttons
        // (LobbyUI.SetVisible fixes), HUD raycast swallowing clicks (defused),
        // locked cursor (OnGameReturned unlocks), players moving in lobby
        // (phase gate) — all fixed since. So: flip GameManager back to Lobby;
        // every machine reacts via OnGameReturned.
        Debug.Log("[Match] Returning to lobby (soft reset).");
        if (GameManager.Instance != null)
            GameManager.Instance.ServerReturnToLobby();
        else
            Debug.LogWarning("[Match] No GameManager — cannot return to lobby.");
    }

    /// <summary>TEAM DERIVATION: even player slots = RED team (0), odd slots =
    /// BLUE team (1). Uses the unique colour index the spawn manager assigns
    /// (0-based), which equals the spawn slot. Server + clients can call
    /// (reads synced values).</summary>
    public static int TeamOf(int colourIndex) => colourIndex % 2;

    /// <summary>Team index of the local player (-1 if unknown).</summary>
    public int LocalTeam
    {
        get
        {
            var pc = GetComponentInParent<PlayerColour>();
            return pc != null && pc.PlayerIndex.Value >= 0 ? TeamOf(pc.PlayerIndex.Value) : -1;
        }
    }
}
