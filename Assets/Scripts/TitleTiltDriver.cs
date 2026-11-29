using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

// Per-rect driver for the Balatro-style pseudo-3D tilt (UI/CRTitleTilt).
// Sits on the title logo's RectTransform and owns a material instance for
// every Graphic under it so the whole title bends as one 3D plane.
//
// Slimmed port of the card game's CardTiltDriver: the tilt math (mouse force,
// idle wobble, canvas-root affine, per-vertex w projection) is identical; all
// burn/dissolve code and the hand-fan edge damping are removed (a title is
// not a fanned card).
public class TitleTiltDriver : MonoBehaviour
{
    public const string ShaderName = "UI/CRTitleTilt";

    [Header("Tilt feel")]
    [SerializeField] public float fov = 90f;          // virtual camera FOV (perspective strength)
    [SerializeField] public float maxLean = 0.12f;    // rad; hard cap on the tilt angle (~7 deg)
    [SerializeField] public float maxStretch = 1.2f;  // shader hard cap: corner magnification vs rest
    [SerializeField] public float wobblePower = 1f;   // idle wobble strength (0 = still)
    [SerializeField] public float hoverSpeed = 7f;    // how fast `hovering` eases to its target (1/s)
    [SerializeField] public bool cullBack = true;     // hide the title when its face turns away
    [Tooltip("Tilt toward the mouse (like the cards). Off = idle wobble only (attract mode).")]
    [SerializeField] public bool followMouse = true;
    [Tooltip("Always = idle wobble never stops (title logo). OnlyNearCursor = wobble only while the cursor is over/near the rect (buttons).")]
    [SerializeField] public WobbleMode wobbleMode = WobbleMode.Always;
    [Tooltip("Shrinks the hover/wobble trigger area by this many canvas px on EACH edge (OnlyNearCursor mode). Use this when the visual card is scaled bigger than its button — the card overlaps the neighbour, and without a shrink, hovering one card also wakes the neighbour. Negative = enlarge.")]
    [SerializeField] public float hoverShrink = 0f;

    public enum WobbleMode { Always, OnlyNearCursor }

    static readonly int PropR0 = Shader.PropertyToID("_R0");
    static readonly int PropR1 = Shader.PropertyToID("_R1");
    static readonly int PropR2 = Shader.PropertyToID("_R2");
    static readonly int PropDist = Shader.PropertyToID("_Dist");
    static readonly int PropCull = Shader.PropertyToID("_CullBack");
    static readonly int PropMaxStretch = Shader.PropertyToID("_MaxStretch");
    static readonly int PropPivotShift = Shader.PropertyToID("_PivotShift");
    static readonly int PropChildMat0 = Shader.PropertyToID("_ChildMat0");
    static readonly int PropChildMat1 = Shader.PropertyToID("_ChildMat1");
    static readonly int PropChildInv0 = Shader.PropertyToID("_ChildInv0");
    static readonly int PropChildInv1 = Shader.PropertyToID("_ChildInv1");

    class RectMat { public Material m; }

    readonly List<RectMat> mats = new List<RectMat>();
    Canvas canvas;
    float hovering, hoverTarget;
    float seed, wobbleRate;

    void Awake()
    {
        seed = Random.value;
        wobbleRate = 0.9f + Mathf.Repeat(seed, 0.5f);   // original: 0.9 + mod(rand_seed, 0.5)

        canvas = GetComponentInParent<Canvas>();
        if (canvas == null)
        {
            Debug.LogError("TitleTiltDriver: no Canvas found in the parents -- put the title under a Canvas.");
            enabled = false;
            return;
        }

        var shader = Shader.Find(ShaderName);
        if (shader == null)
        {
            // BUILD FIX: Shader.Find only finds shaders that are INCLUDED IN THE
            // BUILD. This material is created purely at runtime (never saved as
            // an asset), so nothing referenced the shader by asset — Unity's
            // stripping excluded it and the cards rendered broken/magenta in
            // exported builds (fine in Editor, where every shader is loaded).
            // The shader now LIVES in Assets/Resources/TitleTiltInclude/ which
            // forces Unity to always include it (never delete that folder).
            shader = Resources.Load<Shader>("TitleTiltInclude/TitleTilt");
            if (shader == null)
            {
                Debug.LogError($"TitleTiltDriver: shader '{ShaderName}' not found — check Assets/Resources/TitleTiltInclude/ still contains TitleTilt.shader.");
                enabled = false;
                return;
            }
        }

        // one material instance per Graphic under this rect: the whole title
        // (bg image, sub-images, sprites) bends as ONE plane.
        foreach (var g in GetComponentsInChildren<Graphic>(true))
        {
            var m = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            g.material = m;
            mats.Add(new RectMat { m = m });
        }
        PushUniforms();   // sane uniforms before the first render
    }

    // 0 = flat, 1 = full mouse tilt
    public void SetHover(float target) => hoverTarget = Mathf.Clamp01(target);

    void OnDisable() => hovering = 0f;

    void OnDestroy()
    {
        for (int i = 0; i < mats.Count; i++)
            if (mats[i].m != null) Destroy(mats[i].m);
        mats.Clear();
    }

    void LateUpdate() => PushUniforms();

    /// <summary>RectangleContainsScreenPoint with an inset (px on each edge,
    /// canvas units). Negative inset enlarges. Inset clamps so the rect can
    /// never invert.</summary>
    static bool ContainsScreenPoint(RectTransform rt, Vector2 sp, Camera cam, float inset)
    {
        if (Mathf.Approximately(inset, 0f))
            return RectTransformUtility.RectangleContainsScreenPoint(rt, sp, cam);
        var size = rt.rect.size;
        var half = size * 0.5f;
        float ix = Mathf.Max(0f, half.x - inset);
        float iy = Mathf.Max(0f, half.y - inset);
        if (ix <= 0f || iy <= 0f) return false;
        // Reuse the engine test via a temp scale trick is unreliable; do the
        // math directly in the rect's own space (same transform as the
        // engine's ScreenPointToLocalPointInRectangle).
        if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(rt, sp, cam, out var local))
            return false;
        return Mathf.Abs(local.x) <= ix && Mathf.Abs(local.y) <= iy;
    }

    void PushUniforms()
    {
        if (mats.Count == 0) return;
        var body = (RectTransform)transform;
        Vector2 size = body.rect.size;
        // rect CENTRE shift in pivot space: v.vertex is relative to the rect's
        // pivot, which can sit anywhere ((0.5,1) etc.). The shader's rotation
        // assumes CENTRE space, so the shift is (pivot - 0.5) * size.
        Vector2 pivotShift = Vector2.Scale((Vector2)body.pivot - new Vector2(0.5f, 0.5f), size);
        float diag = Mathf.Max(size.magnitude, 1f);
        float t = Mathf.Tan(fov * Mathf.Deg2Rad * 0.5f);
        float dist = diag * 0.5f / Mathf.Max(t, 0.01f);

        // hovering eases toward the target: mouse over the title = lean in.
        // Uses the SHRUNK rect when hoverShrink != 0 — the visual card can be
        // bigger than its button (cardScale > 1), but the trigger area stays
        // button-sized so neighbouring cards don't light each other up.
        if (followMouse)
        {
            var cam = canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay ? canvas.worldCamera : null;
            hoverTarget = ContainsScreenPoint(body, Input.mousePosition, cam, hoverShrink) ? 1f : 0f;
        }
        hovering = Mathf.MoveTowards(hovering, hoverTarget, Time.deltaTime * hoverSpeed);

        // mouse -> rect-local px, y-flip, clamped to the HALF-EXTENT box so a
        // mouse far off-title can't whip the lean.
        Vector2 force;
        if (followMouse && RectTransformUtility.ScreenPointToLocalPointInRectangle(body, Input.mousePosition, null, out var mouseLocal))
        {
            Vector2 m = mouseLocal;
            m.y = -m.y;
            var half = size * 0.5f;
            m = new Vector2(Mathf.Clamp(m.x, -half.x, half.x), Mathf.Clamp(m.y, -half.y, half.y));
            force = hovering * 0.5f * m / diag;
        }
        else force = Vector2.zero;

        // idle wobble: drift runs ALWAYS or ONLY while the cursor is near,
        // per WobbleMode. The mouse tilt stacks on top when hovering.
        bool wobbleOn = wobbleMode == WobbleMode.Always || hovering > 0.001f;
        float wa = wobblePower * Mathf.Repeat(Time.time * wobbleRate, Mathf.PI * 2f);
        if (wobbleOn)
            force += new Vector2(Mathf.Cos(wa), Mathf.Sin(wa)) * 0.05f * wobblePower;
        force = new Vector2(Mathf.Clamp(force.x, -1f, 1f), Mathf.Clamp(force.y, -1f, 1f));

        // hard cap: force IS the rotation angle (radians), so clamping its
        // magnitude to maxLean bounds the lean no matter how far the mouse goes
        float mag = force.magnitude;
        if (mag > maxLean) force *= maxLean / mag;

        // rotation rows: the force IS the tilt
        float b = force.x, c = -force.y;
        float sb = Mathf.Sin(b), cb = Mathf.Cos(b), sc = Mathf.Sin(c), cc = Mathf.Cos(c);
        // spin wobble folded in as a pre-rotation about z (same WobbleMode gating)
        float spin = wobbleOn ? wobblePower * 0.05f * Mathf.Sin(Time.time * wobbleRate + seed * 123.8985f) : 0f;
        float ss = Mathf.Sin(spin), cs = Mathf.Cos(spin);
        Vector4 r0 = new Vector4(cb * cs, -cb * ss, -sb, 0f);
        Vector4 r1 = new Vector4(sb * sc * cs + cc * ss, cc * cs - sb * sc * ss, cb * sc, 0f);
        Vector4 r2 = new Vector4(sb * cc * cs - sc * ss, -sb * cc * ss - sc * cs, cb * cc, 0f);

        // canvas-root -> rect-space affine from the REAL transform chain: uGUI
        // bakes batch meshes relative to the CANVAS ROOT, so mapping v.vertex
        // through this affine keeps the tilt rect-anchored for ANY layout.
        Matrix4x4 rootToBody = body.worldToLocalMatrix * canvas.transform.localToWorldMatrix;
        var c0 = rootToBody.GetRow(0);
        var c1 = rootToBody.GetRow(1);
        float det = c0.x * c1.y - c0.y * c1.x;
        float invDet = 1f / (Mathf.Abs(det) < 1e-6f ? 1e-6f : det);
        var i0 = new Vector4(c1.y * invDet, -c0.y * invDet, (c0.y * c1.w - c1.y * c0.w) * invDet, 0f);
        var i1 = new Vector4(-c1.x * invDet, c0.x * invDet, (c1.x * c0.w - c0.x * c1.w) * invDet, 0f);

        for (int i = 0; i < mats.Count; i++)
        {
            var m2 = mats[i].m;
            m2.SetVector(PropChildMat0, c0);
            m2.SetVector(PropChildMat1, c1);
            m2.SetVector(PropChildInv0, i0);
            m2.SetVector(PropChildInv1, i1);
            m2.SetVector(PropR0, r0);
            m2.SetVector(PropR1, r1);
            m2.SetVector(PropR2, r2);
            m2.SetFloat(PropDist, dist);
            m2.SetFloat(PropCull, cullBack ? 1f : 0f);
            m2.SetFloat(PropMaxStretch, Mathf.Max(maxStretch, 1f));
            m2.SetVector(PropPivotShift, pivotShift);
        }
    }
}
