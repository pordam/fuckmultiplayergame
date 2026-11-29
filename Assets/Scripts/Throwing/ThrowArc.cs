using UnityEngine;

/// <summary>
/// Aim predictor for throws: dotted trajectory + landing ring.
/// Physics-identical to the real throw (same velocity formula, same gravity),
/// sampled as discrete points. Enable/Disable the GameObject to show/hide.
/// </summary>
public class ThrowArc : MonoBehaviour
{
    [Header("References")]
    [Tooltip("LineRenderer for the dotted arc (on a child or this object).")]
    public LineRenderer line;
    [Tooltip("Landing marker (a flat ring/quad/circle).")]
    public Transform landingMarker;

    [Header("Settings")]
    public int samplePoints = 30;
    [Tooltip("How many seconds of flight to simulate.")]
    public float maxSimTime = 2.5f;
    [Tooltip("Height where the marker sits (floor level). Set to your ground Y, or leave 0 for 'physics raycast down' mode.")]
    public float groundHeight = 0f;
    [Tooltip("If true, landing height comes from a downward raycast at the predicted XZ point.")]
    public bool raycastLanding = true;

    private static readonly Vector3 Gravity = Physics.gravity;

    private void Awake()
    {
        SetVisible(false);
    }

    public void SetVisible(bool visible)
    {
        if (line != null) line.enabled = visible;
        // LANDING MARKER REMOVED: the marker sphere was disabled weeks ago (it
        // rendered inside the player); per design it's gone for good. Arc line
        // only. The marker code is kept harmless (null/hidden-safe) in case a
        // marker ever returns.
        if (landingMarker != null) landingMarker.gameObject.SetActive(false);
    }

    /// <summary>Recalculate the arc from a start position with a start velocity.</summary>
    public void UpdateArc(Vector3 start, Vector3 velocity)
    {
        if (line == null) return;

        Vector3 landing = start;
        bool landed = false;

        if (line.positionCount != samplePoints) line.positionCount = samplePoints;

        float step = maxSimTime / samplePoints;
        Vector3 pos = start;
        Vector3 vel = velocity;

        for (int i = 0; i < samplePoints; i++)
        {
            line.SetPosition(i, pos);

            // semi-implicit Euler — matches Unity's physics closely enough for preview
            vel += Gravity * step;
            pos += vel * step;

            // landing: crossed the ground plane
            float floorY = groundHeight;
            if (raycastLanding)
            {
                if (Physics.Raycast(new Vector3(pos.x, 200f, pos.z), Vector3.down,
                    out var hit, 400f, ~0, QueryTriggerInteraction.Ignore))
                    floorY = hit.point.y;
            }

            if (!landed && pos.y <= floorY)
            {
                landing = new Vector3(pos.x, floorY + 0.05f, pos.z);
                landed = true;
            }
        }

        if (!landed)
            landing = new Vector3(pos.x, groundHeight + 0.05f, pos.z);

        if (landingMarker != null)
            landingMarker.position = landing;
    }
}