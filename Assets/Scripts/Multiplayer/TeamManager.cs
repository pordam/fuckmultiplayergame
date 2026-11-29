using System.Text;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// SERVER-authoritative team assignments, synced to all clients.
///
/// TEAMS: 0 = RED (rats), 1 = BLUE (mice). Even spawn slots default to RED,
/// odd to BLUE (preserves the existing even/odd convention).
///
/// SHUFFLE: host button - every player randomly reassigned, auto-balanced
/// (team sizes differ by at most 1, by construction of the deal-out).
/// SWITCH: any player, anytime in the lobby - moves themselves to the other
/// team (no balance restriction; Shuffle is the balancer).
///
/// SYNC: rosters are a NetworkVariable of a serializable STRUCT (fixed
/// 4-slot array) - NOT strings. NGO 2.x cannot serialize
/// NetworkVariable<string> (fallback serializer throws at initialize), and
/// both the codegen attribute and manual
/// UserNetworkVariableSerialization registration proved unreliable in this
/// build. INetworkSerializable structs always serialize correctly.
/// </summary>
public class TeamManager : NetworkBehaviour
{
    public static TeamManager Instance { get; private set; }

    /// <summary>One player team assignment (serializable pair).</summary>
    public struct TeamAssignment : INetworkSerializable
    {
        public ulong ClientId;
        public int Team; // 0 = RED, 1 = BLUE

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref ClientId);
            serializer.SerializeValue(ref Team);
        }
    }

    /// <summary>The full team state - up to 4 players (project cap).</summary>
    public struct TeamRosterState : INetworkSerializable
    {
        public TeamAssignment P0, P1, P2, P3;
        public int Count; // how many entries are valid

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref Count);
            serializer.SerializeValue(ref P0);
            serializer.SerializeValue(ref P1);
            serializer.SerializeValue(ref P2);
            serializer.SerializeValue(ref P3);
        }
    }

    /// <summary>The synced team state (server writes, all read).</summary>
    public NetworkVariable<TeamRosterState> Roster = new NetworkVariable<TeamRosterState>(
        new TeamRosterState { Count = 0 },
        NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

    /// <summary>Per-client team, server-side working set (source of truth for
    /// the server; clients read the synced Roster struct).</summary>
    private readonly System.Collections.Generic.Dictionary<ulong, int> _teams = new();

    private void Awake() => Instance = this;

    public override void OnNetworkSpawn()
    {
        if (NetworkManager.Singleton != null)
        {
            NetworkManager.Singleton.OnClientConnectedCallback += _ => RebuildAndSync();
            NetworkManager.Singleton.OnClientDisconnectCallback += clientId => { _teams.Remove(clientId); RebuildAndSync(); };
        }

        if (IsServer)
            RebuildAndSync();
    }

    /// <summary>SERVER: assign a default team for a newly connected player.
    /// Even slots to RED. DEFAULT only — never overrides an existing team
    /// (lobby shuffle/switch): the respawn path re-enters here and must not
    /// clobber the player's chosen team back to spawn-slot parity.</summary>
    public void ServerAssignDefaultTeam(ulong clientId, int spawnIndex)
    {
        if (!IsServer) return;
        if (_teams.ContainsKey(clientId)) return; // keep shuffle/switch choice
        _teams[clientId] = spawnIndex % 2; // even = RED(0), odd = BLUE(1)
        RebuildAndSync();
    }

    /// <summary>Team of a client (0=RED, 1=BLUE). Works on server AND clients
    /// (server reads its working dict; clients scan the synced Roster struct).
    /// Falls back to slot parity.</summary>
    public int GetTeam(ulong clientId)
    {
        if (IsServer && _teams.TryGetValue(clientId, out int serverTeam))
            return serverTeam;

        var roster = Roster.Value;
        for (int i = 0; i < roster.Count && i < 4; i++)
        {
            var entry = i == 0 ? roster.P0 : i == 1 ? roster.P1 : i == 2 ? roster.P2 : roster.P3;
            if (entry.ClientId == clientId) return entry.Team;
        }
        return (int)(clientId % 2); // fallback: slot parity
    }

    /// <summary>CLIENT request: move myself to the other team. Server-side
    /// validation: only in lobby phase. No balance restriction (any switch
    /// allowed; Shuffle is the balancer).
    ///
    /// RequireOwnership = false: this RPC is about the SENDER's team, not
    /// about the TeamManager object (which the host owns). With RequireOwnership
    /// = true, NGO rejects calls from any non-owner client (P2 couldn't switch).
    /// The sender is identified via rpcParams.Receive.SenderClientId.</summary>
    [ServerRpc(RequireOwnership = false)]
    public void RequestSwitchTeamServerRpc(ServerRpcParams rpcParams = default)
    {
        if (!IsServer) return;
        if (GameManager.Instance != null && GameManager.Instance.CurrentState.Value == GameState.Playing)
            return; // switching locked once the match starts

        ulong clientId = rpcParams.Receive.SenderClientId;
        if (!_teams.TryGetValue(clientId, out int current))
            current = (int)(clientId % 2);

        _teams[clientId] = current == 0 ? 1 : 0;
        RebuildAndSync();
        Debug.Log($"[Teams] Client {clientId} switched to team {_teams[clientId]}");

        // RESPAWN WITH THE NEW TEAM'S IDENTITY: players persist across the
        // soft lobby reset (no scene reload), so a team switch must rebuild
        // the player object — otherwise they keep the old prefab (mouse/rat)
        // and the old team's spawn point. Host despawns + respawns them via
        // the spawn manager (which reads the team for prefab + spawn point).
        RespawnPlayerForNewTeam(clientId);
    }

    /// <summary>SERVER: despawn and respawn a client's player object so the
    /// new team's prefab (rat/mouse) and team spawn point apply. Lobby only —
    /// mid-match identity swaps would be chaos.</summary>
    private void RespawnPlayerForNewTeam(ulong clientId)
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || !nm.IsServer) return;
        if (GameManager.Instance != null && GameManager.Instance.CurrentState.Value == GameState.Playing)
            return; // switching locked once the match starts (matches the RPC gate)

        // Find the client's player object.
        NetworkObject player = null;
        if (nm.ConnectedClients.TryGetValue(clientId, out var client))
            player = client.PlayerObject;
        if (player == null) return; // not spawned yet — next spawn picks the new team anyway

        var spawner = FindFirstObjectByType<PlayerSpawnManager>();
        if (spawner == null)
        {
            Debug.LogWarning("[Teams] No PlayerSpawnManager — cannot respawn with new team identity.");
            return;
        }

        ulong newTeam = (ulong)_teams[clientId];
        Debug.Log($"[Teams] Respawning client {clientId} as team {newTeam} (new prefab + spawn point).");
        player.Despawn(destroy: true);
        spawner.SpawnPlayerForTeam(clientId, (int)newTeam);
    }

    /// <summary>HOST: randomly reassign ALL players, auto-balanced (first half
    /// RED, rest BLUE - sizes differ by at most 1 by construction).</summary>
    public void ServerShuffleTeams()
    {
        if (!IsServer) return;
        if (GameManager.Instance != null && GameManager.Instance.CurrentState.Value == GameState.Playing)
            return;

        var ids = new System.Collections.Generic.List<ulong>(NetworkManager.Singleton.ConnectedClientsIds);
        for (int i = ids.Count - 1; i > 0; i--) // Fisher-Yates
        {
            int j = UnityEngine.Random.Range(0, i + 1);
            (ids[i], ids[j]) = (ids[j], ids[i]);
        }

        int half = Mathf.CeilToInt(ids.Count / 2f);
        for (int i = 0; i < ids.Count; i++)
            _teams[ids[i]] = i < half ? 0 : 1;

        RebuildAndSync();
        Debug.Log("[Teams] Shuffled - rosters synced to all clients");

        // RESPAWN EVERYONE (lobby only): same identity rule as Switch — the
        // new team's prefab (rat/mouse) + spawn side must apply, and players
        // persist across the soft lobby reset. Skipping spawns for clients
        // without a live player object (brand-new join race) is safe.
        foreach (var id in ids)
            RespawnPlayerForNewTeam(id);
    }

    /// <summary>SERVER: serialize _teams into the synced Roster struct.</summary>
    private void RebuildAndSync()
    {
        if (!IsServer || NetworkManager.Singleton == null) return;

        var sorted = new System.Collections.Generic.List<ulong>(NetworkManager.Singleton.ConnectedClientsIds);
        sorted.Sort(); // deterministic order

        var roster = new TeamRosterState { Count = Mathf.Min(sorted.Count, 4) };
        var slots = new TeamAssignment[4];
        for (int i = 0; i < roster.Count; i++)
        {
            ulong clientId = sorted[i];
            int team = _teams.TryGetValue(clientId, out int t) ? t : (int)(clientId % 2);
            _teams[clientId] = team;
            slots[i] = new TeamAssignment { ClientId = clientId, Team = team };
        }
        roster.P0 = slots[0]; roster.P1 = slots[1]; roster.P2 = slots[2]; roster.P3 = slots[3];

        Roster.Value = roster;
    }

    /// <summary>Build the display strings for a team (works on server AND
    /// clients - reads the synced Roster struct). Used by the lobby UI.</summary>
    public void GetRosterStrings(out string redNames, out string blueNames)
    {
        var red = new StringBuilder();
        var blue = new StringBuilder();
        var roster = Roster.Value;

        for (int i = 0; i < roster.Count && i < 4; i++)
        {
            var entry = i == 0 ? roster.P0 : i == 1 ? roster.P1 : i == 2 ? roster.P2 : roster.P3;
            if (entry.Team == 0) red.AppendLine($"P{entry.ClientId + 1}");
            else blue.AppendLine($"P{entry.ClientId + 1}");
        }

        redNames = red.Length > 0 ? red.ToString().TrimEnd() : "(empty)";
        blueNames = blue.Length > 0 ? blue.ToString().TrimEnd() : "(empty)";
    }

    /// <summary>Static parity helper - kept for compatibility with existing
    /// even/odd references elsewhere in the codebase.</summary>
    public static int TeamOf(int colourIndex) => colourIndex % 2;
}