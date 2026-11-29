using UnityEngine;
using Unity.Netcode;

/// <summary>
/// Food pickup + throw, tutorial-styled, third person, host-authoritative.
///
/// Controls:
///   E (PickupKey)  â€” grab nearby food (goes to the HoldAnchor)
///   Hold RMB       â€” aim: ThrowArc shows the trajectory + landing point
///   LMB (while aiming) â€” throw: food launches along the arc
///
/// While holding: parkour all works (jump/slide/wallrun/walljump),
/// sprint speed is reduced by holdSprintFactor.
///
/// Networking: pickup/throw are ServerRpcs (host claims + applies impulses â€”
/// no double-grabs, physics authority lives on the host).
/// </summary>
public class PlayerThrowing : NetworkBehaviour
{
    [Header("References")]
    [Tooltip("Player's camera (scene-side is fine â€” resolved at runtime).")]
    public Transform cam;
    [Tooltip("Empty child named HoldAnchor on the prefab where held food sits.")]
    public Transform holdAnchor;
    [Tooltip("The arc predictor component. Optional but recommended.")]
    public ThrowArc arc;
    [Tooltip("PlayerMovementAdvanced â€” for the sprint carry penalty + momentum.")]
    public PlayerMovementAdvanced movement;

    [Header("Pickup")]
    public KeyCode pickupKey = KeyCode.E;
    public float pickupRange = 2.5f;
    public LayerMask whatIsFood;

    [Header("Throwing")]
    public float throwForce = 12f;
    public float throwUpwardForce = 4f;

    [Header("Charge aim")]
    [Tooltip("Seconds of holding RMB to reach full charge (full zoom + max throw bonus).")]
    public float chargeTime = 1.5f;
    [Tooltip("Throw force multiplier at full charge (1.5 = throws 50% farther).")]
    public float chargeThrowBonus = 1.5f;

    [Header("Push (RMB with EMPTY hands)")]
    [Tooltip("Seconds of holding RMB to fully charge the push (zooms in like the throw aim).")]
    public float pushChargeTime = 1.2f;
    [Tooltip("Horizontal dash SPEED at full charge (m/s, charge-scaled). Ground and air dashes travel the same distance — vertical velocity is preserved separately. THE dash distance dial.")]
    public float pushDashSpeed = 4f;
    [Tooltip("Extra upward impulse on the self-dash.")]
    public float pushDashUp = 0.75f;
    [Tooltip("Impulse applied to a player caught by the push hitbox (cat-style fling).")]
    public float pushVictimForce = 3.2f;
    [Tooltip("Extra upward impulse on the flung victim.")]
    public float pushVictimUp = 1.5f;
    [Tooltip("Victim movement freeze (seconds) after being pushed. 0 = no stun.")]
    public float pushStun = 1f;
    [Tooltip("Push hitbox reach along the camera direction.")]
    public float pushRange = 1.6f;
    [Tooltip("Push hitbox thickness (sphere-cast radius).")]
    public float pushRadius = 0.5f;
    [Tooltip("A recently-pushed player can't be pushed again for this long (prevents push-lock wars). Server-enforced.")]
    public float pushVictimCooldown = 1.5f;

    // Static: shared across ALL pushers so two players can't bypass each
    // other's cooldowns. clientId -> time until pushable again (server-side).
    private static readonly System.Collections.Generic.Dictionary<ulong, float> _pushedUntil = new();

    [Header("Carry penalty")]
    [Range(0.1f, 1f)]
    public float holdSprintFactor = 0.7f; // 1 = no penalty

    public const string HoldAnchorName = "HoldAnchor";

    private FoodItem _held;
    private bool _aiming;
    private float _chargeStart;

    /// <summary>NETCODE: the food WE carry, derived from the synced
    /// HolderClientId (works on every machine, including non-host players).
    /// The server-side _held stays as a duplicate-claim guard on the host.</summary>
    private FoodItem LocallyHeldFood
    {
        get
        {
            foreach (var f in FindObjectsByType<FoodItem>(FindObjectsSortMode.None))
                if (f.HeldByLocal) return f;
            return null;
        }
    }

    private void Start()
    {
        // NETCODE: puppets never run local input.
        var netObj = GetComponentInParent<NetworkObject>();
        if (netObj != null && !netObj.IsOwner) { enabled = false; return; }
    }

    public override void OnNetworkSpawn()
    {
        if (!IsOwner) enabled = false;
    }

    private void Update()
    {
        if (!enabled) return;

        if (cam == null)
        {
            var c = Camera.main;
            if (c != null) cam = c.transform;
        }

        HandlePickup();
        HandleAimAndThrow();
        HandlePush();
    }

    // ---------------- PUSH (empty-handed RMB) ----------------

    private bool _pushCharging;
    private float _pushChargeStart;

    /// <summary>EMPTY-HANDED RMB = PUSH. Hold to charge (camera zooms via the
    /// shared aim-zoom), release to fire. On release: sphere-cast along the
    /// CAMERA direction â€” if a player is caught, the dash cancels and the
    /// VICTIM is flung (cat-style, food dropped); otherwise the DASH fires
    /// (self impulse along the camera direction). Server validates the hit
    /// (anti-cheat + cooldowns) and relays the fling to the victim's machine
    /// via a targeted rpc â€” same trust model as the cat's fling.</summary>
    private void HandlePush()
    {
        bool rmb = Input.GetMouseButton(1);
        bool charging = rmb && LocallyHeldFood == null; // empty hands only

        // SLIDE GATE: pushing mid-slide rockets the player (dash impulse x the
        // slide's low friction and momentum = orbit-escape velocity). While
        // sliding the push is fully disabled: a press is swallowed, a charge is
        // dropped, and a release fires NOTHING. The next press after the slide
        // ends starts a fresh charge.
        bool sliding = movement != null && movement.sliding;
        if (sliding)
        {
            if (charging && !_pushWasCharging) _pushWasCharging = true; // swallow this press
            _pushCharging = false;
            return;
        }

        if (charging && !_pushCharging) _pushChargeStart = Time.time;
        _pushCharging = charging;

        // Share the aim-zoom with the throw (whichever is charging drives it;
        // HandleAimAndThrow only zooms while holding food, so no conflict).
        float pushCharge = charging ? Mathf.Clamp01((Time.time - _pushChargeStart) / pushChargeTime) : 0f;
        var tpc = FindFirstObjectByType<ThirdPersonCam>();
        if (tpc != null) tpc.SetAimZoom(charging ? pushCharge : 0f);

        // RELEASE = fire.
        if (!rmb && _pushWasCharging)
        {
            float charge = Mathf.Clamp01((Time.time - _pushChargeStart) / pushChargeTime);
            Vector3 dir = cam != null ? cam.forward : transform.forward;
            dir.y = 0f;
            dir.Normalize();

            // Local pre-hit: was someone in the hitbox at release? (The
            // server re-validates; this decides local dash vs. rpc path.)
            var victim = PushFindVictim(dir);
            if (victim != null)
            {
                RequestPushServerRpc(victim.GetComponent<NetworkObject>(), dir, charge);
            }
            else
            {
                // DASH: owner-authoritative impulse (like throw's local launch).
                DoDash(dir, charge);
                RequestDashServerRpc(dir, charge); // audit log; position sync handles visuals
            }
        }
        _pushWasCharging = _pushCharging;
    }
    private bool _pushWasCharging;

    /// <summary>Sphere-cast along the camera direction for another PLAYER.</summary>
    private PlayerThrowing PushFindVictim(Vector3 dir)
    {
        var hits = Physics.SphereCastAll(transform.position + Vector3.up * 0.05f, pushRadius, dir,
            pushRange, ~0, QueryTriggerInteraction.Ignore);
        PlayerThrowing best = null;
        float bestDist = float.MaxValue;
        foreach (var h in hits)
        {
            if (h.collider.transform.root == transform.root) continue; // skip self
            var other = h.collider.GetComponentInParent<PlayerThrowing>();
            if (other == null || other == this) continue;
            if (h.distance < bestDist) { bestDist = h.distance; best = other; }
        }
        return best;
    }

    /// <summary>LOCAL dash impulse (runs on the pusher's machine, owner-auth
    /// physics — same trust model as the local throw launch).
    ///
    /// GROUND/AIR PARITY: a raw additive impulse produces very different
    /// distances on ground (groundDrag bleeds the speed almost immediately →
    /// short hop) vs air (no drag → speed persists → flies far). Instead the
    /// horizontal velocity is SET to a fixed dash speed (charge-scaled), so
    /// ground and air dashes travel the same horizontal distance; a mid-air
    /// push simply also keeps whatever vertical velocity you already had
    /// (jump+push = same reach, more airtime).</summary>
    private void DoDash(Vector3 dir, float charge)
    {
        var rb = GetComponent<Rigidbody>();
        if (rb == null) return;
        float scale = Mathf.Lerp(0.5f, 1f, charge); // tap = half push, full charge = max

        float dashSpeed = pushDashSpeed * scale;
        var v = rb.linearVelocity;
        float horizontal = new Vector2(v.x, v.z).magnitude;

        // Take the FASTER of current horizontal momentum or the dash speed —
        // dashing out of a sprint doesn't slow you down, dashing from standstill
        // always gives at least the dash speed.
        float outSpeed = Mathf.Max(horizontal, dashSpeed);
        rb.linearVelocity = dir * outSpeed + Vector3.up * Mathf.Max(v.y, pushDashUp * scale);

        // DASH WINDOW: tell the movement script to suspend its speed clamp +
        // drag while this dash plays out — otherwise SpeedControl (clamping to
        // moveSpeed ~1 m/s at rat scale) kills the dash the frame after it
        // starts ("ground push is barely a dash").
        if (movement == null) movement = GetComponent<PlayerMovementAdvanced>();
        if (movement != null) movement.OpenDashWindow(0.35f);
    }

    // (Push tuning fields live at the top of the class, in the
    //  "Push (RMB with EMPTY hands)" header block.)

    // ---------------- PUSH NETWORKING (server-validated) ----------------

    /// <summary>PUSHER â†’ SERVER: I claim I pushed this player. Server re-checks
    /// range + victim cooldown (anti-cheat, shared cooldown dictionary), then
    /// relays the fling to the VICTIM's machine â€” the exact trust model of the
    /// cat's fling (victim's owner applies the impulse to itself).</summary>
    [ServerRpc]
    private void RequestPushServerRpc(NetworkObjectReference victimRef, Vector3 dir, float charge)
    {
        if (!victimRef.TryGet(out var victimNo)) return;
        var victim = victimNo.GetComponent<PlayerThrowing>();
        if (victim == null) return;

        ulong victimId = victimNo.OwnerClientId;

        // Server-side validation: distance sane + victim not on push-cooldown.
        float d = Vector3.Distance(transform.position, victim.transform.position);
        if (d > pushRange + pushRadius + 1f) return; // too far to be a real hit
        if (_pushedUntil.TryGetValue(victimId, out float until) && Time.time < until) return; // cooldown
        _pushedUntil[victimId] = Time.time + pushVictimCooldown;

        // SERVER drops the victim's food claim first (server-owned variable â€”
        // same order as the cat fling).
        foreach (var f in FindObjectsByType<FoodItem>(FindObjectsSortMode.None))
            if (f.HolderClientId.Value == victimId)
                f.ClearHolder();

        float scale = Mathf.Lerp(0.5f, 1f, Mathf.Clamp01(charge));
        var rpcParams = new ClientRpcParams
        {
            Send = new ClientRpcSendParams { TargetClientIds = new[] { victimId } }
        };
        PushVictimClientRpc(dir, pushVictimForce * scale, pushVictimUp, pushStun, rpcParams);
        Debug.Log($"[Push] {name} pushed {victim.name} (dir={dir}, scale={scale:F2})");
    }

    /// <summary>Dash relay: the pusher's dash is owner-authoritative locally,
    /// but non-owners (puppets) only move via ClientNetworkTransform â€” which
    /// already replays the position. This rpc exists only as a hook for a
    /// future dash VFX/sound on other machines; physics needs no relay.</summary>
    [ServerRpc]
    private void RequestDashServerRpc(Vector3 dir, float charge)
    {
        // Intentionally physics-free (position sync handles the visuals).
        // Kept server-side so the push event is auditable in one place.
        Debug.Log($"[Push] {name} dashed (charge={charge:F2})");
    }

    /// <summary>Runs ON THE VICTIM'S MACHINE (targeted rpc â€” same pattern as
    /// CatAI.FlingClientRpc): impulse + short movement freeze + drop held food.</summary>
    [ClientRpc]
    private void PushVictimClientRpc(Vector3 dir, float force, float up, float stun, ClientRpcParams rpcParams = default)
    {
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

        // Short stun (same restricted flag the cat fling uses).
        var pm = player.GetComponent<PlayerMovementAdvanced>();
        if (pm != null && stun > 0f)
        {
            pm.restricted = true;
            CancelInvoke(nameof(UnstunLocal));
            Invoke(nameof(UnstunLocal), stun);
        }

        // FOOD DROP: victim releases held food with a pop (cat-fling behaviour).
        foreach (var f in FindObjectsByType<FoodItem>(FindObjectsSortMode.None))
        {
            if (f.HeldByLocal)
            {
                f.ReleaseAndLaunch(dir * 0.8f + Vector3.up * 0.5f);
                Debug.Log("[Push] Food knocked out of the victim's hands");
            }
        }
    }

    private void UnstunLocal()
    {
        var player = NetworkManager.Singleton != null && NetworkManager.Singleton.LocalClient != null
            ? NetworkManager.Singleton.LocalClient.PlayerObject
            : null;
        if (player == null) return;
        var pm = player.GetComponent<PlayerMovementAdvanced>();
        if (pm != null) pm.restricted = false;
    }

    // ---------------- PICKUP ----------------

    private void HandlePickup()
    {
        if (LocallyHeldFood != null) return;
        if (!Input.GetKeyDown(pickupKey)) return;

        // Closest grabable food in front of us (generous radius).
        var hits = Physics.SphereCastAll(transform.position, 0.5f, transform.forward, pickupRange, whatIsFood);
        FoodItem best = null;
        float bestDist = float.MaxValue;
        foreach (var h in hits)
        {
            var f = h.collider.GetComponentInParent<FoodItem>();
            if (f == null || !f.IsGrabable) continue;
            if (f.StoredByTeam.Value >= 0 && !FoodReachable(f)) continue; // goal-stored: must reach INTO the can
            if (h.distance < bestDist) { bestDist = h.distance; best = f; }
        }

        // Fallback: nearest grabable food in any direction (third person is forgiving).
        if (best == null)
        {
            foreach (var f in FindObjectsByType<FoodItem>(FindObjectsSortMode.None))
            {
                if (!f.IsGrabable) continue;
                float d = Vector3.Distance(transform.position, f.transform.position);
                if (d < pickupRange && d < bestDist)
                {
                    if (f.StoredByTeam.Value >= 0 && !FoodReachable(f)) continue; // goal-stored gate
                    { bestDist = d; best = f; }
                }
            }
        }

        if (best != null)
        {
            RequestPickupServerRpc(best.GetComponent<NetworkObject>());
            return;
        }

        // No loose ball in range â€” try a STEAL (player-held food within range).
        TrySteal();
    }

    /// <summary>GOAL-STOLEN GATE: food stamped as stored in a goal (the
    /// trashcan) requires line-of-sight to pick up â€” the trashcan's own convex
    /// hull blocks the ray unless the player is reaching in through the open
    /// top. Ordinary floor food stays LOS-free (original design, q3).</summary>
    private bool FoodReachable(FoodItem f)
    {
        Vector3 from = transform.position + Vector3.up * 0.05f;
        Vector3 to = f.transform.position;
        Vector3 dir = to - from;
        float dist = dir.magnitude;
        if (dist < 0.05f) return true;

        // Blocked by world geometry (the can's hull) between hand and food?
        if (Physics.Raycast(from, dir / dist, out var hit, dist, ~0, QueryTriggerInteraction.Ignore))
        {
            // The ray terminating ON the food's own colliders = reachable.
            return hit.collider.transform.root == f.transform.root
                || hit.distance >= dist - 0.05f;
        }
        return true;
    }

    // ---------------- STEAL ----------------

    [Header("Steal")]
    [Tooltip("Seconds after being stolen from that the victim cannot steal back FROM THAT THIEF (can still steal from others / grab loose balls).")]
    public float stealLockoutSeconds = 3f;

    /// <summary>Server-wide steal lockouts: (lockedPlayer, target) â†’ unlock time.
    /// Meaning: lockedPlayer may not steal from target until the time. STATIC
    /// because steal RPCs execute on the host's copy of whichever player sent
    /// them â€” a per-instance dict would never see pairs recorded by other
    /// players' RPCs. Server-only access.</summary>
    private static readonly System.Collections.Generic.Dictionary<(ulong locked, ulong target), float> _stealLockouts = new();

    /// <summary>No loose ball nearby: find a player within pickupRange holding
    /// food and attempt to steal it (works even while they aim â€” q4a; no
    /// line-of-sight check â€” q3; same 2.5m range as pickup â€” q2).</summary>
    private void TrySteal()
    {
        var nm = NetworkManager.Singleton;
        if (nm == null) return;

        foreach (var client in nm.ConnectedClientsList)
        {
            var po = client.PlayerObject;
            if (po == null || !po.IsSpawned || po.transform == transform) continue;
            float d = Vector3.Distance(transform.position, po.transform.position);
            if (d > pickupRange) continue;

            foreach (var f in FindObjectsByType<FoodItem>(FindObjectsSortMode.None))
            {
                if (f.HolderClientId.Value != client.ClientId) continue;
                RequestStealServerRpc(po, f.GetComponent<NetworkObject>());
                return;
            }
        }
    }

    /// <summary>SERVER: validate the steal, enforce the 3s victimâ†’thief lockout
    /// (q1b â€” the victim can still steal from OTHERS or grab loose balls), then
    /// hand the ball to the stealer INSTANTLY â€” server re-claims it for the
    /// stealer (ownership transfer + synced HolderClientId move the ball's
    /// anchor to the stealer on every machine; no pop, no loose-ball beat).</summary>
    [ServerRpc(RequireOwnership = true)]
    private void RequestStealServerRpc(NetworkObjectReference victimRef, NetworkObjectReference foodRef)
    {
        if (!victimRef.TryGet(out var victimNo)) return;
        if (!foodRef.TryGet(out var foodNo)) return;
        var food = foodNo.GetComponent<FoodItem>();
        if (food == null) return;

        ulong victimId = victimNo.OwnerClientId;
        ulong stealerId = OwnerClientId;
        if (victimId == stealerId) return;
        if (food.HolderClientId.Value != victimId) return; // already dropped / stolen by someone else

        // LOCKOUT SEMANTICS: entries are stored as (locked, target) â€” the VICTIM
        // (locked) may not steal from the THIEF (target) for 3s after being
        // stolen from. At steal time: the stored key is (victim, thief), but the
        // question being asked is "may the STEALER take from the VICTIM?" â€”
        // i.e. lookup (stealerId, victimId). Store and lookup intentionally use
        // opposite orders: stealing from P1 locks (P1â†’thief); P1's later attempt
        // to steal back queries (P1, thief) and finds it.
        var storeKey = (victimId, stealerId);
        var lookupKey = (stealerId, victimId);
        if (_stealLockouts.TryGetValue(lookupKey, out float until) && Time.time < until)
        {
            Debug.Log($"[Steal] P{stealerId + 1} locked out of stealing back from P{victimId + 1} for another {until - Time.time:F1}s");
            return;
        }
        _stealLockouts[storeKey] = Time.time + stealLockoutSeconds;

        Debug.Log($"[Steal] P{stealerId + 1} stole the food from P{victimId + 1}!");

        // INSTANT HANDOFF: claim directly for the stealer. ServerClaim clears
        // the old holder, sets the new one, and transfers food ownership â€” the
        // victim's carry-follow stops on the HolderClientId sync, and the
        // stealer's LocallyHeldFood picks it up on the same sync. One beat.
        food.ServerClaim(stealerId);
    }


    [ServerRpc(RequireOwnership = true)]
    private void RequestPickupServerRpc(NetworkObjectReference foodRef)
    {
        if (!foodRef.TryGet(out var foodNo)) return;
        var food = foodNo.GetComponent<FoodItem>();
        if (food == null || !food.IsGrabable) return;

        // Host: claim it. The holder's machine (the caller) then simulates the
        // carry locally and their ClientNetworkTransform syncs it to everyone.
        food.ServerClaim(OwnerClientId);
        _held = food; // server-side instance (host's copy of this player object)
    }

    /// <summary>Finds the hold anchor: prefers the serialized field, then exact
    /// name, then the space-tolerant variant.</summary>
    private Transform FindHoldAnchor()
    {
        if (holdAnchor != null) return holdAnchor;
        var a = transform.Find(HoldAnchorName);
        if (a != null) return a;
        return transform.Find("Hold Anchor");
    }

    // ---------------- AIM + THROW ----------------

    private void HandleAimAndThrow()
    {
        bool rmb = Input.GetMouseButton(1);
        var carrying = LocallyHeldFood;
        bool aiming = carrying != null && rmb;

        // CHARGE-AIM: track how long RMB has been held (only while actually
        // aiming with food). 0 at press â†’ 1 at full charge.
        if (aiming && !_aiming) _chargeStart = Time.time;
        _aiming = aiming;
        float charge = _aiming ? Mathf.Clamp01((Time.time - _chargeStart) / chargeTime) : 0f;

        // CHARGE THROW BONUS: full zoom = +50% throw force (the farther-throw
        // reward for holding the aim).
        float bonusScale = Mathf.Lerp(1f, chargeThrowBonus, charge);

        // Feed the charge to the camera (ThirdPersonCam zooms on FOV while
        // aiming â€” the combat cam is gone; Basic style always stays active).
        var tpc = FindFirstObjectByType<ThirdPersonCam>();
        if (tpc != null) tpc.SetAimZoom(_aiming ? charge : 0f);

        if (arc != null)
            arc.SetVisible(_aiming);

        if (_aiming && cam != null && arc != null)
        {
            arc.UpdateArc(holdAnchor != null ? holdAnchor.position : transform.position,
                          CurrentThrowVelocity(bonusScale));
        }

        if (_aiming && Input.GetMouseButtonDown(0) && carrying != null)
        {
            Vector3 velocity = CurrentThrowVelocity(bonusScale);

            Debug.Log($"[Throw] LMB on P{NetworkManager.Singleton.LocalClientId}: carrying={carrying.name}, charge={charge:F2}, velocity={velocity}");

            // NETCODE client-prediction: launch LOCALLY this frame (owner-auth
            // physics = our machine owns the flight). Waiting for the ServerRpc
            // round-trip let the carry logic / transform sync stomp the velocity
            // (ball dropped with no arc on P2).
            carrying.ReleaseAndLaunch(velocity);

            // server bookkeeping (clears holder claim + relays the launch to
            // any other machines' ReleaseAndLaunch for their kinematic copies)
            RequestThrowServerRpc(carrying.GetComponent<NetworkObject>(), velocity);
        }
    }

    /// <summary>NETCODE ownership heal â€” called by SceneCameraBinder for the local
    /// player. The OnNetworkSpawn gate can mis-read IsOwner=false during the
    /// spawn race (same as PlayerMovementAdvanced); a disabled script can't heal
    /// itself, so the binder asks us to retry ownership checks when re-enabled.</summary>
    public void HealOwnership()
    {
        if (!enabled && IsOwner)
            enabled = true;
    }

    /// <summary>Velocity for the throw AND the arc â€” one formula, preview never lies.
    /// forceScale applies the charge bonus (1 = normal, up to 1.5 at full charge).</summary>
    private Vector3 CurrentThrowVelocity(float forceScale = 1f)
    {
        Vector3 dir = cam != null ? cam.forward : transform.forward;
        Vector3 inherit = Vector3.zero;
        if (movement != null)
        {
            var rb = movement.GetComponent<Rigidbody>();
            if (rb != null)
            {
                var v = rb.linearVelocity;
                inherit = new Vector3(v.x, 0f, v.z);
            }
        }
        return dir * throwForce * forceScale + Vector3.up * throwUpwardForce + inherit;
    }

    [ServerRpc(RequireOwnership = true)]
    private void RequestThrowServerRpc(NetworkObjectReference foodRef, Vector3 velocity)
    {
        if (!foodRef.TryGet(out var foodNo)) return;
        var food = foodNo.GetComponent<FoodItem>();
        if (food == null || !food.IsHeld) return;
        if (food.HolderClientId.Value != OwnerClientId) return; // only the holder throws

        // SERVER: clear the server-owned holder state FIRST (clients may not
        // write it), then relay the physical launch to the owner's machine â€”
        // owner-auth physics means the impulse must be applied there.
        food.ClearHolder();

        var owner = food.NetworkObject.OwnerClientId;
        ApplyThrowClientRpc(foodRef, velocity, owner);
    }

    [ClientRpc]
    private void ApplyThrowClientRpc(NetworkObjectReference foodRef, Vector3 velocity, ulong ownerId)
    {
        // The owner already launched locally (client prediction). This relay is
        // for OTHER machines: switch their copy out of "carried" state so it
        // follows the synced flight instead of snapping back to an anchor.
        if (NetworkManager.Singleton.LocalClientId == ownerId) return;
        if (!foodRef.TryGet(out var foodNo)) return;
        var food = foodNo.GetComponent<FoodItem>();
        if (food == null) return;

        food.OnRemoteReleased();
    }

    // ---------------- CARRY PENALTY ----------------

    private void LateUpdate()
    {
        if (movement == null) return;
        // Sprint ceiling scales while carrying; parkour untouched.
        movement.SpeedMultiplier = LocallyHeldFood != null ? holdSprintFactor : 1f;
    }
}



