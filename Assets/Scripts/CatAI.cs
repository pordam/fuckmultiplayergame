using UnityEngine;
using Unity.Netcode;
using UnityEngine.AI;

/// <summary>
/// SERVER-AUTHORITATIVE cat enemy (host simulates everything; clients see the
/// synced transform + a synced IsWalking bool for the animator).
///
/// STATES: Roam (random NavMesh walk + idle pauses) → Chase (radius + LOS
/// detection, faster when the prey carries food) → Catch (fling along the
/// player's momentum, stun, food drop, post-catch cooldown) → back to Roam.
///
/// NETCODE: the fling impulse is applied ON THE FLUNG PLAYER'S MACHINE via a
/// targeted ClientRpc (each player's physics is owner-simulated). The food
/// drop follows the same pattern: server clears the holder claim, the owner's
/// machine launches the food. IsWalking syncs via NetworkVariable.
/// </summary>
public class CatAI : NetworkBehaviour
{
    [Header("Speeds")]
    public float roamSpeed = 0.5f;
    public float chaseSpeed = 1.3f;
    public float chaseSpeedFood = 1.6f;

    [Header("Detection")]
    [Tooltip("Radius at which a normal player is noticed.")]
    public float detectRadius = 4f;
    [Tooltip("Radius at which a FOOD-CARRYING player is noticed (bigger).")]
    public float foodDetectRadius = 6f;
    [Tooltip("Escape distance multiplier — cat gives up beyond detectRadius × this.")]
    public float loseRadiusFactor = 1.6f;
    [Tooltip("Distance at which the cat catches (flings) the player.")]
    public float catchRadius = 0.35f;
    [Tooltip("Layers that block the cat's line of sight (furniture, walls).")]
    public LayerMask sightBlockers = ~0;

    [Header("Roam")]
    [Tooltip("How far from home the cat wanders for a roam target.")]
    public float roamRange = 12f;
    [Tooltip("Idle duration range when the cat pauses while roaming (min, max).")]
    public Vector2 idleTimeRange = new Vector2(1.5f, 4f);
    [Tooltip("Sit-and-lick time after a catch before roaming again (min, max).")]
    public Vector2 postCatchIdleRange = new Vector2(1.5f, 2.5f);

    [Header("Fling & Stun")]
    [Tooltip("Horizontal fling impulse along the player's momentum direction.")]
    public float flingForce = 2.5f;
    [Tooltip("Upward kick added to the fling.")]
    public float flingUp = 1.5f;
    [Tooltip("Player movement frozen this long after a fling (doubles as invulnerability).")]
    public float stunDuration = 2f;

    [Header("References")]
    [Tooltip("Auto-resolved from children if left empty.")]
    public Animator animator;

    private NavMeshAgent _agent;
    private State _state = State.Roam;
    private float _stateTimer;
    private Transform _target;
    private float _targetFoodBonus = 1f;
    private readonly System.Collections.Generic.Dictionary<ulong, float> _flungUntil = new();

    // GAME-PHASE GATE: the cat does nothing until the host presses Start
    // (GameManager state flips to Playing). Before that it freezes — no roam,
    // no chase, no catches, animator held on Idle. Checked on ALL machines so
    // the synced transform also holds still pre-start.
    private bool GameRunning =>
        GameManager.Instance != null &&
        GameManager.Instance.CurrentState.Value == GameState.Playing;

    private enum State { Roam, Idle, Chase, PostCatch }

    /// <summary>Animator sync for remote clients (host writes, all read).</summary>
    private readonly NetworkVariable<bool> WalkingNet = new NetworkVariable<bool>(
        true, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

    public override void OnNetworkSpawn()
    {
        WalkingNet.OnValueChanged += (_, now) => ApplyAnimation(now);
        ApplyAnimation(WalkingNet.Value);

        // Remember the scene placement — the lobby-return reset teleports the
        // cat back here and clears any chase state.
        _homePosition = transform.position;
    }

    private Vector3 _homePosition;

    /// <summary>SERVER: return the cat to its scene spawn point and clear all
    /// chase/lockout state (called by MatchManager on lobby return).</summary>
    public void ServerResetToHome()
    {
        if (!IsServer) return;

        _state = State.Roam;
        _target = null;
        _targetFoodBonus = 1f;
        _flungUntil.Clear();
        _stateTimer = 0f;

        if (_agent != null && _agent.isOnNavMesh)
        {
            _agent.ResetPath();
            _agent.Warp(_homePosition); // NavMeshAgent teleport — SetPosition fights the agent
            _agent.speed = roamSpeed;
        }
        else
        {
            transform.position = _homePosition;
        }

        Debug.Log("[Cat] Reset to home position and roam state.");
    }

    private void Start()
    {
        _agent = GetComponent<NavMeshAgent>();
        if (_agent == null) _agent = gameObject.AddComponent<NavMeshAgent>();
        if (animator == null) animator = GetComponentInChildren<Animator>();

        // Rat-scale defaults if the component is fresh.
        if (_agent.radius < 0.05f) _agent.radius = 0.06f;
        if (_agent.height < 0.05f) _agent.height = 0.1f;
        if (_agent.speed < 0.01f) _agent.speed = roamSpeed;
    }

    private void Update()
    {
        // GAME-PHASE GATE: freeze everything until the host starts the game.
        // Applies on every machine — the host skips simulation, clients keep
        // the animator pinned to Idle so nobody sees a pre-start strutter.
        if (!GameRunning)
        {
            if (_agent != null && _agent.isOnNavMesh && _agent.hasPath) _agent.ResetPath();
            SetWalking(false);
            _state = State.Roam; // resume from roam when the game starts
            _target = null;
            return;
        }

        if (!IsServer) return; // host simulates; clients animate via WalkingNet

        if (_agent == null || !_agent.isActiveAndEnabled || !_agent.isOnNavMesh)
        {
            if (Time.frameCount % 300 == 0)
                Debug.LogWarning("[Cat] No NavMesh under the cat — bake one (Window > AI > Navigation). Cat frozen until then.");
            SetWalking(false);
            return;
        }

        switch (_state)
        {
            case State.Roam: TickRoam(); break;
            case State.Idle: TickIdle(); break;
            case State.Chase: TickChase(); break;
            case State.PostCatch: TickPostCatch(); break;
        }

        SetWalking(_state == State.Chase || _state == State.Roam);
    }

    // ---------------- STATE TICKS (server) ----------------

    private void TickRoam()
    {
        var prey = FindTarget();
        if (prey != null) { BeginChase(prey); return; }

        if (!_agent.hasPath || _agent.remainingDistance < 0.3f)
        {
            _state = State.Idle;
            _stateTimer = Random.Range(idleTimeRange.x, idleTimeRange.y);
            _agent.ResetPath();
        }
    }

    private void TickIdle()
    {
        var prey = FindTarget();
        if (prey != null) { BeginChase(prey); return; }

        _stateTimer -= Time.deltaTime;
        if (_stateTimer <= 0f)
        {
            PickRoamDestination();
            _state = State.Roam;
        }
    }

    private void TickChase()
    {
        if (_target == null) { _state = State.Roam; _agent.ResetPath(); return; }

        float dist = FlatDistance(transform.position, _target.position);

        if (dist > detectRadius * _targetFoodBonus * loseRadiusFactor)
        {
            _target = null;
            _state = State.Roam;
            PickRoamDestination();
            return;
        }

        if (dist <= catchRadius)
        {
            FlingTarget(_target);
            _target = null;
            _state = State.PostCatch;
            _stateTimer = Random.Range(postCatchIdleRange.x, postCatchIdleRange.y);
            _agent.ResetPath();
            return;
        }

        // Speed escalates while the prey carries food.
        _agent.speed = (_targetFoodBonus > 1f) ? chaseSpeedFood : chaseSpeed;
        _agent.SetDestination(_target.position);
    }

    private void TickPostCatch()
    {
        _stateTimer -= Time.deltaTime;
        if (_stateTimer <= 0f)
        {
            _state = State.Roam;
            PickRoamDestination();
        }
    }

    // ---------------- TARGETING (server) ----------------

    private Transform FindTarget()
    {
        Transform best = null;
        float bestScore = float.MaxValue;
        float bestBonus = 1f;

        if (NetworkManager.Singleton == null) return null;

        foreach (var client in NetworkManager.Singleton.ConnectedClientsList)
        {
            var playerObj = client.PlayerObject;
            if (playerObj == null || !playerObj.IsSpawned) continue;

            Transform t = playerObj.transform;
            float dist = FlatDistance(transform.position, t.position);

            // Skip recently-flung players — during their stun/invuln window the
            // cat loses interest entirely (otherwise it hovers over the stunned
            // rat and re-catches the instant the sit ends — the catch loop).
            if (_flungUntil.TryGetValue(client.ClientId, out float until) && Time.time < until)
                continue;

            bool carrying = PlayerCarriesFoodServer(client.ClientId);
            float noticeRadius = carrying ? foodDetectRadius : detectRadius;
            if (dist > noticeRadius) continue;
            if (!HasLineOfSight(t.position)) continue;

            // Food-carriers are prioritized (their radius is bigger anyway).
            float score = dist * (carrying ? 0.5f : 1f);
            if (score < bestScore) { bestScore = score; best = t; bestBonus = carrying ? foodDetectRadius / detectRadius : 1f; }
        }

        _targetFoodBonus = best != null ? bestBonus : 1f;
        return best;
    }

    private bool PlayerCarriesFoodServer(ulong clientId)
    {
        foreach (var f in FindObjectsByType<FoodItem>(FindObjectsSortMode.None))
            if (f.HolderClientId.Value == clientId) return true;
        return false;
    }

    private bool HasLineOfSight(Vector3 playerPos)
    {
        Vector3 from = transform.position + Vector3.up * 0.1f; // cat eye height
        Vector3 to = playerPos + Vector3.up * 0.05f;           // rat body
        Vector3 dir = to - from;
        float dist = dir.magnitude;
        if (dist < 0.01f) return true;

        // Blocked only if world geometry sits BETWEEN cat and player. The ray
        // terminating ON the player (or within a small epsilon) = visible.
        if (Physics.Raycast(from, dir / dist, out var hit, dist, sightBlockers, QueryTriggerInteraction.Ignore))
            return hit.distance >= dist - 0.15f;
        return true;
    }

#if UNITY_EDITOR
    private void OnDrawGizmosSelected()
    {
        // Detection/catch radii at a glance.
        Gizmos.color = Color.yellow;
        Gizmos.DrawWireSphere(transform.position, detectRadius);
        Gizmos.color = new Color(1f, 0.5f, 0f);
        Gizmos.DrawWireSphere(transform.position, foodDetectRadius);
        Gizmos.color = Color.red;
        Gizmos.DrawWireSphere(transform.position, catchRadius);

        // Current chase line + LOS verdict.
        if (_target != null)
        {
            Gizmos.color = HasLineOfSight(_target.position) ? Color.green : Color.gray;
            Gizmos.DrawLine(transform.position + Vector3.up * 0.1f, _target.position + Vector3.up * 0.05f);
        }
    }
#endif

    private void BeginChase(Transform t)
    {
        _state = State.Chase;
        _target = t;
        Debug.Log($"[Cat] CHASE → {t.name}");
    }

    // ---------------- CATCH / FLING (server → owner rpc) ----------------

    private void FlingTarget(Transform t)
    {
        var playerNo = t.GetComponent<NetworkObject>();
        if (playerNo == null) return;

        ulong clientId = playerNo.OwnerClientId;

        // Invulnerability: a recently-flung player can't be re-flung instantly.
        if (_flungUntil.TryGetValue(clientId, out float until) && Time.time < until) return;
        _flungUntil[clientId] = Time.time + stunDuration;

        // q4 = (C): fling along the player's OWN momentum; away-from-cat fallback.
        Vector3 dir = Vector3.zero;
        var rb = t.GetComponent<Rigidbody>();
        if (rb != null)
        {
            var v = rb.linearVelocity;
            dir = new Vector3(v.x, 0f, v.z);
        }
        if (dir.sqrMagnitude < 0.01f)
            dir = new Vector3(t.position.x - transform.position.x, 0f, t.position.z - transform.position.z);
        if (dir.sqrMagnitude < 0.01f) dir = Vector3.forward;
        dir.Normalize();

        Debug.Log($"[Cat] CAUGHT {t.name} — fling dir={dir} force={flingForce}");

        // SERVER: pop the food claim(s) first (server-owned variable).
        foreach (var f in FindObjectsByType<FoodItem>(FindObjectsSortMode.None))
            if (f.HolderClientId.Value == clientId)
                f.ClearHolder();

        // Targeted rpc: only the flung player's machine applies impulse/stun/drop.
        var rpcParams = new ClientRpcParams
        {
            Send = new ClientRpcSendParams { TargetClientIds = new[] { clientId } }
        };
        FlingClientRpc(dir, flingForce, flingUp, stunDuration, rpcParams);
    }

    /// <summary>Runs ON THE FLUNG PLAYER'S MACHINE — but on the CAT's object, so
    /// all component lookups must resolve the LOCAL PLAYER explicitly (the flung
    /// player is this machine's LocalClient.PlayerObject). Grabbing components
    /// with GetComponent here returned the CAT's (null rb — no fling, no stun).
    /// Applies the fling impulse, freezes movement, and pops the food out.</summary>
    [ClientRpc]
    private void FlingClientRpc(Vector3 dir, float force, float up, float stun, ClientRpcParams rpcParams = default)
    {
        // The flung player IS this machine's local player (the rpc was targeted).
        var player = NetworkManager.Singleton != null && NetworkManager.Singleton.LocalClient != null
            ? NetworkManager.Singleton.LocalClient.PlayerObject
            : null;
        if (player == null) return;

        var rb = player.GetComponent<Rigidbody>();
        if (rb != null)
        {
            rb.linearVelocity = new Vector3(rb.linearVelocity.x, Mathf.Max(rb.linearVelocity.y, 0f), rb.linearVelocity.z);
            rb.AddForce(dir * force + Vector3.up * up, ForceMode.Impulse);
        }

        // STUN: freeze movement for the duration (also the invuln window).
        var pm = player.GetComponent<PlayerMovementAdvanced>();
        if (pm != null)
        {
            pm.restricted = true;
            CancelInvoke(nameof(Unstun));
            Invoke(nameof(Unstun), stun);
        }

        // FOOD DROP: this machine was carrying — release with a pop.
        foreach (var f in FindObjectsByType<FoodItem>(FindObjectsSortMode.None))
        {
            if (f.HeldByLocal)
            {
                f.ReleaseAndLaunch(dir * 0.8f + Vector3.up * 0.5f);
                Debug.Log("[Cat] Food dropped by the fling");
            }
        }
    }

    private void Unstun()
    {
        // Same lookup rule as FlingClientRpc: this script lives on the CAT, the
        // flung player is the local player on the machine that received the rpc.
        var player = NetworkManager.Singleton != null && NetworkManager.Singleton.LocalClient != null
            ? NetworkManager.Singleton.LocalClient.PlayerObject
            : null;
        if (player == null) return;

        var pm = player.GetComponent<PlayerMovementAdvanced>();
        if (pm != null) pm.restricted = false;
    }

    // ---------------- ROAM HELPERS (server) ----------------

    private void PickRoamDestination()
    {
        for (int i = 0; i < 8; i++)
        {
            Vector2 circle = Random.insideUnitCircle * roamRange;
            Vector3 candidate = transform.position + new Vector3(circle.x, 0f, circle.y);
            if (NavMesh.SamplePosition(candidate, out var hit, 2f, NavMesh.AllAreas))
            {
                _agent.speed = roamSpeed;
                _agent.SetDestination(hit.position);
                return;
            }
        }
        // No valid point found — Roam tick retries next frame.
    }

    // ---------------- ANIMATION (all machines) ----------------

    private void SetWalking(bool walking)
    {
        if (IsServer && WalkingNet.Value != walking) WalkingNet.Value = walking;
        if (IsServer) ApplyAnimation(walking);
    }

    private void ApplyAnimation(bool walking)
    {
        if (animator == null) return;
        // Both bools driven from one state so the controller's rule
        // (Idle: IsIdle&&!IsWalking / Walk: !IsIdle&&IsWalking) always holds.
        animator.SetBool("IsWalking", walking);
        animator.SetBool("IsIdle", !walking);
    }

    private static float FlatDistance(Vector3 a, Vector3 b)
    {
        var d = b - a; d.y = 0f;
        return d.magnitude;
    }
}
