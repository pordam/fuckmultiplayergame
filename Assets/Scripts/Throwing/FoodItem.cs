using UnityEngine;
using Unity.Netcode;

/// <summary>
/// A food item on the map. Sports-physics only (no damage).
///
/// Ownership model (NGO-correct):
///   • HolderClientId (server-written NetworkVariable) — who carries it.
///   • While held: kinematic on ALL machines; the HOLDER's copy follows its own
///     HoldAnchor, and the food's ClientNetworkTransform (owner-auth) syncs that
///     position to everyone. No parenting (NGO forbids NetworkObject under
///     non-NetworkObject parents).
///   • While free/flying: only the OWNING machine simulates physics (everyone
///     else keeps it kinematic and receives position via the same transform sync).
///     Ownership transfers to the picker on pickup, so the thrower simulates
///     their own throw's flight.
///   • Collision with the current holder is ignored while carried (a kinematic
///     body overlapping the holder's capsule would shove them through the floor).
/// </summary>
public class FoodItem : NetworkBehaviour
{
    [Header("References")]
    [Tooltip("Rigidbody on this object (required).")]
    public Rigidbody rb;

    /// <summary>Server-authoritative current holder (ulong.MaxValue = none).</summary>
    public NetworkVariable<ulong> HolderClientId = new NetworkVariable<ulong>(
        ulong.MaxValue, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

    /// <summary>OWNER STAMP (end-of-round scoring): which team has "stored" this
    /// food — set server-side when the food comes to rest inside a goal zone.
    /// -1 = unclaimed (never scored, or stolen back out and not re-stored).
    /// The round tally counts these stamps, NOT live zone contents.</summary>
    public NetworkVariable<int> StoredByTeam = new NetworkVariable<int>(
        -1, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

    private readonly System.Collections.Generic.List<Collider> _ignoredColliders = new();

    private void Awake()
    {
        if (rb == null) rb = GetComponent<Rigidbody>();

        // CCD (Continuous Dynamic): food is small and thrown fast — discrete
        // steps can leap past thin geometry in one tick (intermittent floor
        // tunneling). Sweeping the full path per tick prevents it. Cost is
        // negligible for a handful of small bodies. Enforced in Awake so any
        // new food prefab variant can't forget the setting.
        if (rb.collisionDetectionMode != CollisionDetectionMode.ContinuousDynamic)
            rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
    }

    public bool IsHeld => HolderClientId.Value != ulong.MaxValue;

    /// <summary>True on the machine whose player carries this food.</summary>
    public bool HeldByLocal =>
        IsHeld && NetworkManager.Singleton != null &&
        HolderClientId.Value == NetworkManager.Singleton.LocalClientId;

    /// <summary>Grabable whenever nobody carries it (clients read the synced value).</summary>
    public bool IsGrabable => !IsHeld;

    /// <summary>Called on the OWNING machine when a throw happens: unfreezes
    /// physics and applies the throw velocity (the ClientNetworkTransform then
    /// syncs the flight to everyone). Does NOT write server-owned state — the
    /// ServerRpc already cleared HolderClientId before relaying.</summary>
    public void ReleaseAndLaunch(Vector3 totalVelocity)
    {
        // NETCODE: stop carry-follow IMMEDIATELY on this machine — don't wait for
        // the server's HolderClientId sync (the round-trip window was letting the
        // carry logic re-snap the food to the anchor and wipe the velocity).
        _locallyReleased = true;

        // PHYSICS: the food releases INSIDE the holder's capsule (the anchor is
        // chest-height on the body). Re-enabling collision while overlapping lets
        // the solver depenetrate-eat the horizontal velocity (X/Z zeroed every
        // frame). So: keep ignoring the holder for now, eject along the throw
        // direction, and restore collisions after the food is clear (see Update).
        _collisionRestoreAt = Time.time + 0.25f;
        _ejectDirection = totalVelocity.normalized;
        if (_ejectDirection.sqrMagnitude < 0.01f) _ejectDirection = transform.forward;

        rb.isKinematic = false;
        rb.linearVelocity = totalVelocity; // full velocity incl. upward component

        // WALL-HUG FIX: the old eject skipped a fixed 0.5m forward — over five
        // body-lengths at rat scale. Hugging a wall, that landing point was
        // INSIDE the wall, and the ball tunneled straight through on the next
        // physics step. Now: ray ahead along the eject line and skip only as
        // far as the first obstacle allows (minus a hair for its surface).
        Vector3 eject = _ejectDirection;
        float skip = 0.08f; // just enough to clear our own capsule at rat scale
        if (Physics.Raycast(transform.position, eject, out var wallHit, 0.5f,
            ~0, QueryTriggerInteraction.Ignore))
        {
            // Don't count our own collider as an obstacle.
            if (wallHit.collider.transform.root != transform.root)
                skip = Mathf.Max(0.02f, wallHit.distance - 0.02f);
        }
        var pos = transform.position + eject * skip;
        transform.position = pos;
        rb.position = pos;
    }

    private bool _locallyReleased;

    private float _collisionRestoreAt = -1f;
    private Vector3 _ejectDirection = Vector3.forward;

    private void LateUpdate()
    {
        // restore holder collisions only once the food has left the overlap
        if (_collisionRestoreAt > 0f && Time.time >= _collisionRestoreAt)
        {
            IgnoreHolderCollisions(false);
            _collisionRestoreAt = -1f;
        }
    }

    /// <summary>Called on NON-owner machines when a remote throw happens: drop
    /// out of carried-follow mode so the synced flight plays. Never touches
    /// physics or server state — the owner's sync is the authority.</summary>
    public void OnRemoteReleased()
    {
        IgnoreHolderCollisions(false);
        rb.isKinematic = true; // follow the synced transform (owner simulates)
    }

    private void Update()
    {
        // NETCODE: _locallyReleased — after a throw, the local machine must STOP
        // treating this as carried IMMEDIATELY. HolderClientId only syncs to
        // "none" after a server round-trip; during that window the carry-follow
        // snapped the food back to the anchor and the kinematic toggle wiped the
        // launch velocity (the "ball drops with no arc" bug).
        if (_locallyReleased)
        {
            if (!HeldByLocal) _locallyReleased = false; // server state caught up
        }

        if (HeldByLocal && !_locallyReleased)
        {
            rb.isKinematic = true;

            // ignore collisions with the holder while carried (set once per attach)
            if (_ignoredColliders.Count == 0) IgnoreHolderCollisions(true);

            var anchor = ResolveLocalAnchor();
            if (anchor != null)
                transform.SetPositionAndRotation(anchor.position, anchor.rotation);
        }
        else
        {
            // NETCODE: holder-collision restore is DELAYED (handled by
            // _collisionRestoreAt in LateUpdate) — restoring here while the food
            // still overlaps the holder's capsule lets the solver eat the throw's
            // horizontal velocity. Don't restore in this branch.

            // physics authority: only the owning machine simulates; everyone else
            // is kinematic and follows the synced transform.
            bool amOwner = NetworkManager.Singleton != null &&
                           NetworkObject.OwnerClientId == NetworkManager.Singleton.LocalClientId;
            rb.isKinematic = !amOwner;
        }
    }

    private bool _wasHeld;

    private void LateUpdateWasHeld()
    {
        // NETCODE: on the frame the throw releases the food, the impulse applied
        // in ServerThrow can be overwritten by the transform-sync (the last carried
        // position wins and the ClientNetworkTransform zeroes the flight on
        // non-host machines — symptom: "P2's throw just drops"). Re-assert the
        // velocity transition once after release so the throw launches on all
        // machines with the owner's arc.
        if (_wasHeld && !IsHeld)
        {
            if (NetworkObject.OwnerClientId == NetworkManager.Singleton.LocalClientId)
                rb.isKinematic = false; // owner keeps simulating the flight
        }
        _wasHeld = IsHeld;
    }

    /// <summary>SERVER: claim for a player (also transfers ownership so the
    /// holder's machine simulates carry + flight and syncs it).</summary>
    public void ServerClaim(ulong clientId)
    {
        HolderClientId.Value = clientId;
        _locallyReleased = false; // new carry cycle (server-side instance)
        NetworkObject.ChangeOwnership(clientId);
    }

    /// <summary>SERVER: release with a throw impulse (ownership stays with the
    /// thrower — their machine simulates the flight).</summary>
    public void ServerThrow(Vector3 impulse, Vector3 throwerVelocity)
    {
        rb.isKinematic = false;
        rb.linearVelocity = throwerVelocity;
        rb.AddForce(impulse, ForceMode.Impulse);
        HolderClientId.Value = ulong.MaxValue;
    }

    /// <summary>SERVER-only: clears the holder claim (clients may not write the
    /// server-owned NetworkVariable). Physical launch happens on the owner via
    /// ReleaseAndLaunch.</summary>
    public void ClearHolder()
    {
        HolderClientId.Value = ulong.MaxValue;
    }

    // ---------------- helpers ----------------

    private Transform ResolveLocalAnchor()
    {
        var player = NetworkManager.Singleton.LocalClient != null
            ? NetworkManager.Singleton.LocalClient.PlayerObject
            : null;
        if (player == null) return null;

        var a = player.transform.Find(PlayerThrowing.HoldAnchorName);
        if (a == null) a = player.transform.Find("Hold Anchor");
        return a;
    }

    private void IgnoreHolderCollisions(bool ignore)
    {
        Transform holder = null;

        if (HeldByLocal)
        {
            var player = NetworkManager.Singleton.LocalClient != null
                ? NetworkManager.Singleton.LocalClient.PlayerObject
                : null;
            if (player != null) holder = player.transform;
        }
        else if (IsHeld && NetworkManager.Singleton != null &&
                 NetworkManager.Singleton.ConnectedClients.TryGetValue(HolderClientId.Value, out var client))
        {
            if (client.PlayerObject != null) holder = client.PlayerObject.transform;
        }

        if (holder == null) return;

        var mine = GetComponent<Collider>();
        foreach (var c in holder.GetComponentsInChildren<Collider>(true))
        {
            Physics.IgnoreCollision(mine, c, ignore);
            if (ignore) _ignoredColliders.Add(c);
        }
        if (!ignore) _ignoredColliders.Clear();
    }
}