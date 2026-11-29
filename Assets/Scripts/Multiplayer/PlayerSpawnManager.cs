using Unity.Netcode;
using UnityEngine;

/// <summary>
/// Approves connections and spawns players at designated spawn points.
/// </summary>
[DefaultExecutionOrder(-10)]
public class PlayerSpawnManager : MonoBehaviour
{
    [SerializeField] private Transform[] _spawnPoints;

    [Header("Team Spawn Points (optional)")]
    [Tooltip("Spawn points for the RED team (rat). If empty, players use _spawnPoints.")]
    [SerializeField] private Transform[] _redSpawnPoints;
    [Tooltip("Spawn points for the BLUE team (mouse). If empty, players use _spawnPoints.")]
    [SerializeField] private Transform[] _blueSpawnPoints;

    [Header("Team Prefabs (optional)")]
    [Tooltip("Prefab for the RED team. If empty, uses the NetworkManager's global PlayerPrefab.")]
    [SerializeField] private GameObject _redPlayerPrefab;
    [Tooltip("Prefab for the BLUE team (rat). If empty, uses the NetworkManager's global PlayerPrefab.")]
    [SerializeField] private GameObject _bluePlayerPrefab;

    [Tooltip("Rotate spawned players to face their team's spawn rotation.")]
    [SerializeField] private bool _faceSpawnDirection = true;

    private int _nextSpawnIndex;
    private int _redSpawnCounter, _blueSpawnCounter; // round-robin per team
    // clientId â†’ spawn slot (for respawn slot-reuse after team switches)
    private readonly System.Collections.Generic.Dictionary<ulong, int> _slotByClient = new();
    private readonly System.Collections.Generic.Dictionary<ulong, Transform> _lastTeamSpawn =
        new(); // clientId â†’ last spawn point used by the watchdog

    /// <summary>Pick the spawn point array for a client's team. Falls back to
    /// the shared _spawnPoints when team-specific arrays aren't configured or
    /// are exhausted. roundRobin index per team so multiple players spread out.
    /// </summary>
    private Transform GetSpawnPointForTeam(int team, int roundRobinIndex)
    {
        var teamPoints = team == 0 ? _redSpawnPoints : _blueSpawnPoints;
        if (teamPoints == null || teamPoints.Length == 0)
        {
            // Fallback: shared array with team offset so teams don't stack up
            // on the same points (even slots â†’ front of array, odd â†’ back).
            int offset = team == 0 ? 0 : _spawnPoints.Length / 2;
            int idx = (offset + roundRobinIndex) % _spawnPoints.Length;
            return _spawnPoints[idx];
        }
        return teamPoints[roundRobinIndex % teamPoints.Length];
    }

    private void Start()
    {
        if (NetworkManager.Singleton == null) return;
        var nm = NetworkManager.Singleton;
        // SCENE-RELOAD SAFE: after a match's return-to-lobby reload, the
        // NetworkManager persists but THIS scene instance of PlayerSpawnManager
        // is new. ConnectionApprovalCallback is a property whose setter THROWS
        // if already registered (not a C# event) â€” so only set it when empty.
        NetworkManager.Singleton.NetworkConfig.ConnectionApproval = true;
        if (nm.ConnectionApprovalCallback == null)
            nm.ConnectionApprovalCallback = OnApprove;
        nm.OnClientConnectedCallback -= OnClientConnected; // real events: -= then +=
        nm.OnClientConnectedCallback += OnClientConnected;
        nm.OnServerStopped -= OnServerStopped;
        nm.OnServerStopped += OnServerStopped;

        // SCENE-RELOAD RESPAWN: players spawn with destroyWithScene=true, so a
        // match-end reload DESPAWNED everyone â€” and OnClientConnected never
        // fires for already-connected clients. Without this, the reloaded
        // world has no players (camera has nothing to follow, no one can move).
        if (nm.IsServer)
        {
            int index = 0;
            var sorted = new System.Collections.Generic.List<ulong>(nm.ConnectedClientsIds);
            sorted.Sort(); // deterministic slot order across reloads
            foreach (var clientId in sorted)
            {
                NetworkObject existing = null;
                foreach (var c in nm.ConnectedClientsList)
                    if (c.ClientId == clientId) { existing = c.PlayerObject; break; }
                if (existing != null) continue; // still alive â€” don't duplicate

                if (index >= _spawnPoints.Length) break;
                SpawnPlayerAt(clientId, index);
                index++;
            }
        }
    }

    /// <summary>SERVER: (re)spawn a client's player object on demand â€” used by
    /// TeamManager after a team switch so the new team's prefab + spawn point
    /// apply. GetTeam inside SpawnPlayerAt already returns the UPDATED team
    /// (the switch wrote it before respawning). The respawn REUSES the
    /// client's original spawn slot (no new slot consumed â€” repeated switches
    /// must never exhaust the 4-slot cap), but round-robins WITHIN the new
    /// team's point array so the body appears on the correct side.</summary>
    public void SpawnPlayerForTeam(ulong clientId, int team)
    {
        if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer) return;
        // Reuse an already-assigned slot for this client if one exists;
        // otherwise take the next free one (brand-new client safety path).
        if (!_slotByClient.TryGetValue(clientId, out int spawnIndex))
        {
            if (_nextSpawnIndex >= _spawnPoints.Length)
            {
                Debug.LogWarning($"[SpawnManager] SpawnPlayerForTeam: no free spawn slots (used {_nextSpawnIndex}/{_spawnPoints.Length}).");
                return;
            }
            spawnIndex = _nextSpawnIndex++;
            _slotByClient[clientId] = spawnIndex;
        }
        SpawnPlayerAt(clientId, spawnIndex);
    }

    /// <summary>Spawns the player prefab for clientId. Spawn point is chosen
    /// by the client's TEAM (red â†’ red points, blue â†’ blue points), round-
    /// robin within the team. Falls back to the shared _spawnPoints when
    /// team-specific arrays aren't configured. (Shared by the connect path
    /// and the reload-respawn path.)</summary>
    private void SpawnPlayerAt(ulong clientId, int spawnIndex)
    {
        // TEAM-BASED PREFAB: blue team (rat) gets the rat prefab, red gets
        // theirs; fallback = the NetworkManager's global PlayerPrefab. The
        // team is read BEFORE ServerAssignDefaultTeam (which would pin the
        // default) â€” same ordering as the spawn-point choice below.
        int team = 0;
        var teams = FindFirstObjectByType<TeamManager>();
        if (teams != null) team = teams.GetTeam(clientId);

        var prefab = team == 0 ? _redPlayerPrefab
                   : team == 1 ? _bluePlayerPrefab
                   : null;
        if (prefab == null)
            prefab = NetworkManager.Singleton.NetworkConfig.PlayerPrefab;
        if (prefab == null) { Debug.LogError("[SpawnManager] PlayerPrefab is null on NetworkConfig (and no team prefab assigned)!"); return; }

        // TEAM-BASED SPAWN POINT: ask TeamManager which team this client is on,
        // then round-robin through that team's spawn points.
        Transform spawn = GetSpawnPointForTeam(team, team == 0 ? _redSpawnCounter++ : _blueSpawnCounter++);

        // DROP-IN SPAWN: 0.3m above the point â€” a body can never embed in the
        // floor this way (the whole session's spawn-fall bugs were embed-or-
        // race variants). Gravity drops them the last few cm onto the point.
        Vector3 pos = spawn.position + Vector3.up * 0.3f;

        var go = Instantiate(prefab, pos, spawn.rotation);
        var no = go.GetComponent<NetworkObject>();
        if (no == null)
        {
            // NAME THE CULPRIT: this fires when a team prefab slot points at
            // the raw animal FBX/model instead of the full player prefab
            // (the model has no NetworkObject â€” only the assembled player
            // prefab does). The original spawn works because the NetworkConfig
            // slot holds the proper prefab.
            Debug.LogError($"[SpawnManager] '{prefab.name}' has NO NetworkObject component! " +
                           $"team={team} slot used={(team == 0 ? "Red Player Prefab" : "Blue Player Prefab")}. " +
                           "Drag the FULL PLAYER PREFAB (the one with Rigidbody/NetworkObject/PlayerMovementAdvanced) into that slot â€” not the animal FBX/model file.", this);
            Destroy(go);
            return;
        }

        // SPAWN-POSITION PRE-SEED: set the transform BEFORE SpawnAsPlayerObject.
        // NGO serializes the CURRENT transform into the spawn payload, so the
        // owner client's very first synced state is the correct position. The
        // old after-only order left a window where the freshly-owning client
        // committed the PREFAB'S BAKED root position (the rat prefab is saved
        // at x53/z25 — P2 materialized in the void 440m from the map, then
        // fell to y-443).
        no.transform.SetPositionAndRotation(pos, spawn.rotation);

        no.SpawnAsPlayerObject(clientId, destroyWithScene: true);

        // NETCODE: client-auth NetworkTransform spawn race â€” the freshly owning
        // client can commit the prefab's baked position before the server's spawn
        // position lands, then broadcast it (player appears far from the point).
        // Re-affirm the spawn transform on the server after spawn; clients receive
        // it before their first owner-commit wins.
        no.transform.SetPositionAndRotation(pos, spawn.rotation);

        var colour = go.GetComponent<PlayerColour>();
        if (colour != null) colour.ServerAssignUniqueColour(spawnIndex);

        // TEAM: default by spawn slot parity (even â†’ RED, odd â†’ BLUE). Only
        // assigns if the player has no team yet (e.g. brand-new join) â€” never
        // overrides a lobby shuffle/switch.
        if (teams != null) teams.ServerAssignDefaultTeam(clientId, spawnIndex);
        Debug.Log($"[SpawnManager] Spawned player for client {clientId} (team {team}) at {spawn.name}");

        // FALL-THROUGH SAFETY NET: watch the fresh spawn for a few seconds â€”
        // if they sink well below the spawn point (embedded/tunneled/committed
        // a bad position), pull them back up to the drop-in height. Server-side
        // authority: the fix replays to the owner via their transform sync.
        StartCoroutine(RespawnWatchdog(go.transform, pos));
    }

    private System.Collections.IEnumerator RespawnWatchdog(Transform player, Vector3 safePos)
    {
        float deadline = Time.time + 6f;
        while (Time.time < deadline && player != null)
        {
            yield return new WaitForSeconds(0.5f);
            if (player == null) yield break;

            // Sunk more than 1m below the safe spawn height â†’ something went
            // wrong (embed, tunnel, bad commit). Teleport back up.
            if (player.position.y < safePos.y - 1f)
            {
                Debug.LogWarning($"[SpawnManager] {player.name} fell below the spawn area â€” pulling back up.");
                var rb = player.GetComponent<Rigidbody>();
                if (rb != null)
                {
                    rb.position = safePos;
                    rb.linearVelocity = Vector3.zero;
                }
                player.position = safePos;
            }
        }
    }

    private void OnDestroy()
    {
        if (NetworkManager.Singleton == null) return;
        NetworkManager.Singleton.ConnectionApprovalCallback -= OnApprove;
        NetworkManager.Singleton.OnClientConnectedCallback -= OnClientConnected;
        NetworkManager.Singleton.OnServerStopped -= OnServerStopped;
    }

    // Approve up to 4 players; tell NGO we handle spawning ourselves.
    private void OnApprove(NetworkManager.ConnectionApprovalRequest req, NetworkManager.ConnectionApprovalResponse res)
    {
        res.Approved = _nextSpawnIndex < _spawnPoints.Length;
        res.CreatePlayerObject = false;
    }

    // Runs on server only â€” instantiate the player at the next available spawn point.
    private void OnClientConnected(ulong clientId)
    {
        if (!NetworkManager.Singleton.IsServer) return;
        if (_nextSpawnIndex >= _spawnPoints.Length) return;

        int spawnIndex = _nextSpawnIndex++;
        _slotByClient[clientId] = spawnIndex; // remember for team-switch respawns
        SpawnPlayerAt(clientId, spawnIndex);
    }

    // Reset the index when the session ends so the next host starts fresh.
    private void OnServerStopped(bool _) { _nextSpawnIndex = 0; _slotByClient.Clear(); }

    /// <summary>The configured spawn points (for MatchManager's lobby-return
    /// teleport). Transforms only â€” no mutation of spawn bookkeeping.</summary>
    public Transform[] GetSpawnPoints() => _spawnPoints;
}

