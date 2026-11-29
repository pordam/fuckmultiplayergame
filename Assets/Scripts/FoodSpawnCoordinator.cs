using UnityEngine;

/// <summary>
/// FOOD SPAWN COORDINATOR - anti-camping spawn director. Instead of each
/// FoodSpawner ticking on its own timer (players guard one known spawner),
/// ONE coordinator ticks on a global timer and each tick picks a RANDOM
/// spawner (never the same one twice in a row - no streaks, no memorizable
/// cycle). A field-wide Max On Field cap keeps the map from overflowing.
///
/// SETUP: put on any scene object (a plain empty is fine - deliberately a
/// MonoBehaviour, NOT a NetworkBehaviour: NetworkBehaviour.IsServer requires
/// a NetworkObject on the same GameObject and silently returns false without
/// one, which killed all spawning). Spawning is host-only via the
/// NetworkManager singleton check.
/// </summary>
public class FoodSpawnCoordinator : MonoBehaviour
{
    [Header("Timing")]
    [Tooltip("Seconds between spawn ticks. One item appears per tick.")]
    [SerializeField] float spawnInterval = 10f;
    [Tooltip("Delay after the match enters Playing before the first item.")]
    [SerializeField] float initialDelay = 2f;

    [Header("Field cap")]
    [Tooltip("MAX FOOD ITEMS ON THE WHOLE FIELD at once - across all spawners. The real anti-chaos dial: 1-2x player count. 0 = unlimited.")]
    [SerializeField] int maxOnField = 3;

    [Header("Refs")]
    [Tooltip("Leave empty to auto-find all FoodSpawners in the scene.")]
    [SerializeField] FoodSpawner[] spawners;

    float _nextTickAt;
    int _lastIndex = -1;
    bool _running;
    bool _wired;

    void Start()
    {
        // Spawner discovery is DEFERRED to first use (EnsureWired in Update):
        // safer against script execution order than wiring in Start.
        _nextTickAt = Time.time + initialDelay;
    }

    void EnsureWired()
    {
        if (_wired) return;
        _wired = true;
        if (spawners == null || spawners.Length == 0)
            spawners = FindObjectsByType<FoodSpawner>(FindObjectsSortMode.None);
        foreach (var s in spawners)
            if (s != null) s.coordinated = true; // silence their own timers
        if (spawners.Length == 0)
            Debug.LogWarning("[FoodCoordinator] No FoodSpawners found in scene.", this);
        else
            Debug.Log($"[FoodCoordinator] Managing {spawners.Length} spawner(s), interval {spawnInterval}s, field cap {maxOnField}.", this);
    }

    void Update()
    {
        // HOST-ONLY: plain NetworkManager check - works without a
        // NetworkObject on this GameObject (NetworkBehaviour.IsServer
        // required one and always read false, so nothing ever spawned).
        var nm = Unity.Netcode.NetworkManager.Singleton;
        if (nm == null || !nm.IsServer) return;

        EnsureWired();
        if (spawners == null || spawners.Length == 0) return;

        // Match-phase gate (same signal the spawners use).
        var match = MatchManager.Instance;
        bool playing = match != null && match.Phase.Value == MatchPhase.Playing;
        if (!playing)
        {
            if (_running) { _running = false; _nextTickAt = Time.time + initialDelay; } // arm for next match
            return;
        }
        if (!_running) { _running = true; _nextTickAt = Time.time + initialDelay; } // fresh match, fresh first tick

        if (Time.time < _nextTickAt) return;

        // FIELD CAP: overfed field pauses spawns entirely (checked across ALL
        // spawners - the coordinator owns the global limit).
        if (maxOnField > 0 && CountAliveFood() >= maxOnField)
        {
            _nextTickAt = Time.time + 1f; // re-check every second, no spam
            return;
        }

        // RANDOM NO-REPEAT: never the same spawner twice in a row - kills
        // streaks (3 in a row on one counter) AND memorizable cycles.
        int idx = Random.Range(0, spawners.Length);
        if (spawners.Length > 1 && idx == _lastIndex)
            idx = (idx + 1) % spawners.Length;
        _lastIndex = idx;

        var spawner = spawners[idx];
        if (spawner == null) return;

        if (spawner.TrySpawnFood())
            _nextTickAt = Time.time + spawnInterval;
        // else (that spawner hit its own cap): retry next second, same rules
        else
            _nextTickAt = Time.time + 1f;
    }

    static int CountAliveFood()
    {
        int n = 0;
        foreach (var f in FindObjectsByType<FoodItem>(FindObjectsSortMode.None))
        {
            var no = f.GetComponent<Unity.Netcode.NetworkObject>();
            if (no != null && no.IsSpawned) n++;
        }
        return n;
    }
}
