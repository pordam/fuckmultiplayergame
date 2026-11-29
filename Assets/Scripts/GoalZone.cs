using Unity.Netcode;
using UnityEngine;

/// <summary>
/// GOAL ZONE — a team's storage volume (the goal the user decorates). Food
/// that comes to REST inside the zone gets stamped with this zone's team
/// (StoredByTeam on the FoodItem) — that stamp is what end-of-round scoring
/// counts (q1b: ownership model, not live containment).
///
/// Rest detection: food must be inside AND slow for two consecutive scans
/// (0.5s apart) — flying-through balls don't score, landed balls do.
///
/// STEALING STORED FOOD (q2): the enemy can walk in and grab food right out
/// of the goal (normal E pickup — it's loose food). The stamp is overwritten
/// only when the food is RE-STORED in the other goal — possession follows
/// the stamp, and the tally at 0:00 reflects where every item ended up.
///
/// SETUP: GoalZone + NetworkObject + a supported trigger collider (Box/
/// Sphere/Capsule/convex Mesh) sized over the goal interior, on the ROOT.
/// teamThatScoresHere: 0 = RED (even slots), 1 = BLUE (odd slots).
/// </summary>
public class GoalZone : NetworkBehaviour
{
    [Tooltip("Which team's stamp this zone applies (0 = RED/even, 1 = BLUE/odd).")]
    public int teamThatScoresHere;

    private Collider _col;              // scoring volume (trigger) — the wide fallback
    private Collider _hullCol;          // the goal mesh's convex hull — exact shape
    private float _nextScan;
    private bool _exactInsideTest;
    private bool _auditPending;

    /// <summary>Items seen inside-and-slow last scan — rest requires two
    /// consecutive slow scans (0.5s apart) before the stamp lands.</summary>

    private void Start()
    {
        _col = GetComponent<Collider>();
        if (_col == null) _col = GetComponentInChildren<Collider>();
        if (_col == null)
            Debug.LogError("[GoalZone] No collider found - add a trigger collider to the goal.", this);
        else if (!_col.isTrigger)
            Debug.LogWarning("[GoalZone] Collider is not a trigger - recommend isTrigger = true.", this);

        // PREFERRED SHAPE: if a CONVEX MeshCollider exists under this goal (the
        // trashcan's hull), use it for the inside-test. The trigger BOX extends
        // past the can's visual - food resting on the floor beside/under the can
        // lands in the box but OUTSIDE the can, and scored (the bottom-leak
        // bug). The hull matches the can's true shape, so outside = outside.
        foreach (var mc in GetComponentsInChildren<MeshCollider>())
        {
            if (mc.convex && !mc.isTrigger) { _hullCol = mc; break; }
        }

        // ClosestPoint works only on Box/Sphere/Capsule/convex-Mesh colliders -
        // on concave meshes it silently returns "inside" ALWAYS (both-teams-
        // score bug). Require a supported type; fall back to loose bounds.
        _exactInsideTest = _col is BoxCollider || _col is SphereCollider || _col is CapsuleCollider
            || (_col is MeshCollider mc2 && mc2.convex);
        if (!_exactInsideTest && _col != null)
            Debug.LogError($"[GoalZone] '{name}': collider type {_col.GetType().Name} doesn't support exact inside-tests. ADD A BOXCOLLIDER (trigger) to the goal - falling back to loose bounds until then.", this);

        _auditPending = true;
    }

    private void Update()
    {
        if (_auditPending)
        {
            _auditPending = false;
            if (_col != null)
            {
                var b = _col.bounds;
                Debug.Log($"[GoalZone] '{name}' team={teamThatScoresHere} worldBounds min={b.min} max={b.max} (size {b.size})", this);
            }
        }

        if (!IsServer || _col == null) return;

        var match = MatchManager.Instance;
        if (match == null || match.Phase.Value != MatchPhase.Playing) return;

        if (Time.time < _nextScan) return;
        _nextScan = Time.time + 0.25f;

        ScanForRestingFood();
    }

    private void ScanForRestingFood()
    {
        foreach (var f in FindObjectsByType<FoodItem>(FindObjectsSortMode.None))
        {
            if (f.IsHeld) continue; // carried food isn't stored yet

            var p = f.transform.position;

            // Inside-test — when a convex hull exists, require BOTH shapes:
            //   • hull = the can's outer shell (excludes air far around it)
            //   • box  = user-sized to the INTERIOR — rejects the flared foot,
            //     which a convex hull always contains (food resting on the foot
            //     is inside the hull no matter how the hull is computed)
            // The AND is what rejects food leaning on the outside of the can.
            bool inside;
            if (_hullCol != null && _col != _hullCol)
            {
                inside = _hullCol.ClosestPoint(p) == p
                      && _col.ClosestPoint(p) == p;
            }
            else if (_exactInsideTest)
            {
                inside = _col.ClosestPoint(p) == p;
            }
            else
            {
                inside = _col.bounds.Contains(p);
            }

            if (!inside)
            {
                continue;
            }

            // Inside — INSTANT STAMP: first scan where inside AND below the
            // fly-through speed. The two-scan rest confirmation was dropped —
            // it only added latency, and the stamp design makes early
            // stamping harmless: possession persists until re-stored, so a
            // ball that bounces back out is just "stolen, not re-stored."
            var rbVel = f.rb != null ? f.rb.linearVelocity : Vector3.zero;
            if (rbVel.magnitude > 1.0f)
                continue; // flying through - do not stamp yet

            if (f.StoredByTeam.Value != teamThatScoresHere)
            {
                f.StoredByTeam.Value = teamThatScoresHere;
                Debug.Log($"[Goal] Food stored by team {teamThatScoresHere} (item '{f.name}')");
            }
        }
    }
}
