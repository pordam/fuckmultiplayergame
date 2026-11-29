using Unity.Netcode;
using UnityEngine;

/// <summary>
/// FOOD SPAWNER — spawns FoodItem prefabs at this transform every X seconds
/// (host-authoritative). Drop it on your bowl object; the food spawns at the
/// spawner's position + SpawnLift (default 0.15m up, so it drops gently INTO
/// the bowl instead of intersecting its geometry).
///
/// SETUP: empty GameObject (or the bowl itself) → FoodSpawner + NetworkObject.
/// Assign foodPrefabs (the same FoodItem prefabs you placed in the scene).
/// </summary>
public class FoodSpawner : NetworkBehaviour
{
    [Header("Prefab")]
    [Tooltip("FoodItem prefabs to spawn - one is picked at random each spawn (same prefabs as scene food items).")]
    public FoodItem[] foodPrefabs;

    [Header("Timing")]
    [Tooltip("Seconds between spawns.")]
    public float spawnInterval = 10f;
    [Tooltip("Wait this long after the round starts before the first spawn.")]
    public float initialDelay = 2f;

    [Header("Placement")]
    [Tooltip("Upward offset from this transform's position where food spawns.")]
    public float spawnLift = 0.15f;
    [Tooltip("Random horizontal jitter radius (0 = spawn exactly at the transform).")]
    public float spawnJitter = 0.03f;

    [Header("Limits")]
    [Tooltip("Max food items alive from this spawner at once. 0 = unlimited.")]
    public int maxAlive = 5;
    [Tooltip("Only spawn while the match is in the Playing phase.")]
    public bool onlyDuringMatch = true;
    [Tooltip("Set automatically by a FoodSpawnCoordinator: when true this spawner does NOT time its own spawns — the coordinator picks when/where each item appears.")]
    [HideInInspector] public bool coordinated;

    private float _nextSpawnAt;
    private int _spawnedTotal;

    private void Start()
    {
        _nextSpawnAt = Time.time + initialDelay;
    }

    public override void OnNetworkSpawn()
    {
        if (IsServer)
            _nextSpawnAt = Time.time + initialDelay;
    }

    private void Update()
    {
        if (!IsServer) return; // host-authoritative spawning
        if (coordinated) return; // FoodSpawnCoordinator owns the timing
        if (onlyDuringMatch)
        {
            var match = MatchManager.Instance;
            if (match == null || match.Phase.Value != MatchPhase.Playing)
                return;
        }

        if (Time.time < _nextSpawnAt) return;
        if (maxAlive > 0 && AliveCount() >= maxAlive) return; // cap reached — try again next tick

        SpawnFood();
        _nextSpawnAt = Time.time + spawnInterval;
    }

    /// <summary>Spawn one item at this spawner's position (host only).
    /// Public so a FoodSpawnCoordinator can drive it. Returns true if an item
    /// actually spawned (respects this spawner's own maxAlive cap).</summary>
    public bool TrySpawnFood()
    {
        if (maxAlive > 0 && AliveCount() >= maxAlive) return false;
        SpawnFood();
        return true;
    }

    private void SpawnFood()
    {
        if (foodPrefabs == null || foodPrefabs.Length == 0 || foodPrefabs[0] == null)
        {
            Debug.LogError("[FoodSpawner] foodPrefabs array empty or unassigned!", this);
            return;
        }

        Vector3 pos = transform.position + Vector3.up * spawnLift;
        if (spawnJitter > 0f)
        {
            Vector2 r = Random.insideUnitCircle * spawnJitter;
            pos += new Vector3(r.x, 0f, r.y);
        }

        // Pick a random prefab from the array; random Y rotation for variety.
        var prefab = foodPrefabs[Random.Range(0, foodPrefabs.Length)];
        var go = Instantiate(prefab, pos, Quaternion.Euler(0f, Random.Range(0f, 360f), 0f));
        var no = go.GetComponent<NetworkObject>();
        if (no != null)
        {
            no.Spawn(destroyWithScene: true);
            _spawnedTotal++;
            Debug.Log($"[FoodSpawner] spawned food #{_spawnedTotal} at {pos} (alive: {AliveCount()}/{maxAlive})");
        }
        else
        {
            Debug.LogError("[FoodSpawner] foodPrefab has no NetworkObject — food won't sync!", go);
            Destroy(go);
        }
    }

    private int AliveCount()
    {
        int n = 0;
        foreach (var f in FindObjectsByType<FoodItem>(FindObjectsSortMode.None))
        {
            var no = f.GetComponent<NetworkObject>();
            if (no != null && no.IsSpawned) n++;
        }
        return n;
    }
}
