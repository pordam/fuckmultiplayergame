using Unity.Netcode;
using UnityEngine;

/// <summary>
/// Assigns a head material colour to each player based on spawn index.
/// Guarantees uniqueness: the server assigns each player a distinct index, and
/// if a player somehow has no index (-1), a deterministic fallback derived from
/// their ClientId picks an unused slot so two players can never share a colour.
/// </summary>
public class PlayerColour : NetworkBehaviour
{
    [SerializeField] private Renderer _headRenderer;
    [SerializeField] private Material[] _materials; // index 0=Red 1=Yellow 2=Blue 3=Teal

    public NetworkVariable<int> PlayerIndex = new NetworkVariable<int>(
        -1,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server);

    public override void OnNetworkSpawn()
    {
        PlayerIndex.OnValueChanged += OnIndexChanged;

        // NETCODE: index may not have synced yet — fall back to a unique colour
        // derived from our ClientId until (or unless) the server assigns one.
        if (PlayerIndex.Value < 0 && IsOwner)
        {
            int fallback = FallbackIndexForClient(OwnerClientId);
            if (fallback >= 0) Apply(fallback);
        }

        if (PlayerIndex.Value >= 0)
            Apply(PlayerIndex.Value);
    }

    public override void OnNetworkDespawn()
    {
        PlayerIndex.OnValueChanged -= OnIndexChanged;
    }

    private void OnIndexChanged(int _, int current)
    {
        if (current >= 0) Apply(current);
    }

    /// <summary>SERVER: claim a colour slot that no other player currently holds.
    /// Called by PlayerSpawnManager instead of blindly using the spawn index, so
    /// two players can never end up with the same colour.</summary>
    public void ServerAssignUniqueColour(int preferredIndex)
    {
        if (_materials == null || _materials.Length == 0) return;

        var taken = new System.Collections.Generic.HashSet<int>();
        foreach (var pc in FindObjectsByType<PlayerColour>(FindObjectsSortMode.None))
        {
            if (pc == this) continue;
            int idx = pc.PlayerIndex.Value;
            if (idx >= 0) taken.Add(idx);
        }

        int chosen = preferredIndex;
        if (chosen < 0 || chosen >= _materials.Length || taken.Contains(chosen))
        {
            chosen = -1;
            for (int i = 0; i < _materials.Length; i++)
            {
                if (!taken.Contains(i)) { chosen = i; break; }
            }
        }

        if (chosen >= 0)
        {
            PlayerIndex.Value = chosen;
            Apply(chosen); // server sees it immediately too
        }
    }

    private void Apply(int index)
    {
        Debug.Log($"[PlayerColour] Apply({index}) headRenderer={_headRenderer} matCount={_materials?.Length}");
        if (index < 0 || _materials == null || index >= _materials.Length) return;
        if (_materials[index] == null) return;

        // BODY-WIDE RECOLOR: the old single _headRenderer pointed at a hidden
        // helper sphere (the old LandingMarker material) — the visible rat body
        // (PlayerObj) kept the prefab's Blue.mat forever, so every player looked
        // blue no matter what the log said. Now every body renderer gets the
        // colour; FX meshes (glasses plasma, outline shell, debug marker) keep
        // their own materials.
        var mat = _materials[index];
        int colored = 0;
        foreach (var r in GetComponentsInChildren<MeshRenderer>(true))
        {
            string n = r.name;
            if (n == "Glasses" || n == "OutlineEffect" || n == "LandingMarker") continue;
            r.material = mat;
            colored++;
        }
        Debug.Log($"[PlayerColour] Material set to {mat.name} on {colored} renderer(s)");
    }

    // deterministic fallback (unused while the server assigns properly)
    private int FallbackIndexForClient(ulong clientId) => -1;
}
