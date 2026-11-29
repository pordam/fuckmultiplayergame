using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.UIElements;
using UITKButton = UnityEngine.UIElements.Button;
using UGUIImage = UnityEngine.UI.Image;

/// <summary>
/// CARD BUTTON LAYER — uGUI mirror of the lobby's UITK buttons, with the
/// Balatro-style card tilt (TitleTiltDriver + UI/CRTitleTilt shader) that
/// wobbles only when the cursor hovers.
///
/// WHY THIS EXISTS: the lobby's interactive buttons live in UI Toolkit, but
/// the card tilt effect is a uGUI vertex shader (works on Graphic meshes).
/// This component builds uGUI "card" copies of each button ON TOP of the
/// UITK panel with raycastTarget=false — clicks pass THROUGH the cards to
/// the UITK buttons beneath, so one input path (UITK) owns all logic and
/// the cards are purely visual.
/// </summary>
public class LobbyCardButtons : MonoBehaviour
{
    [Header("Card look")]
    [SerializeField] Color cardColor = new Color32(35, 32, 44, 255);
    [SerializeField] Color cardTextColor = new Color32(240, 240, 248, 255);
    [Tooltip("Scale multiplier for sprite cards (1 = exactly cover the UITK button). 1.15 = 15% bigger, nice Balatro overhang. Settable live in the Inspector.")]
    [SerializeField] float cardScale = 1.15f;
    [Tooltip("Scale multiplier for plain fallback cards (no sprite) relative to the button size.")]
    [SerializeField] float fallbackScale = 1f;
    [Tooltip("ON: the hover trigger auto-shrinks to the button's size even when the card visual is scaled bigger (stops hovering Start from also wobbling Quit). OFF: uses the tilt driver's hoverShrink value.")]
    [SerializeField] bool autoHoverShrink = true;
    [Tooltip("OFF: sprite cards show ONLY the sprite (its label is assumed baked into the artwork) — removes the doubled text on Start/Quit/Host/Join. ON: also draw the TMP label on top of sprite cards (use if a sprite has no text in it).")]
    [SerializeField] bool showLabelOnSpriteCards = false;
    [Tooltip("Height of fallback cards (no sprite) in canvas units.")]
    [SerializeField] float fallbackCardHeight = 64f;

    [Header("Tilt")]
    [SerializeField] float tiltFov = 90f;
    [SerializeField] float tiltMaxLean = 0.12f;
    [SerializeField] float tiltWobblePower = 1f;
    [SerializeField] float tiltHoverSpeed = 7f;

    [Header("Pairs (UITK button name + card label + sprite)")]
    [SerializeField] List<CardSpec> cards = new List<CardSpec>
    {
        new CardSpec { uitkButtonName = "host-btn",  label = "Host" },
        new CardSpec { uitkButtonName = "join-btn",  label = "Join" },
        new CardSpec { uitkButtonName = "start-btn", label = "Start" },
        new CardSpec { uitkButtonName = "quit-btn",  label = "Quit" },
        new CardSpec { uitkButtonName = "leave-btn", label = "Leave" },
        new CardSpec { uitkButtonName = "copy-btn",  label = "Copy Code" },
        new CardSpec { uitkButtonName = "shuffle-btn",     label = "Shuffle Teams" },
        new CardSpec { uitkButtonName = "switch-team-btn", label = "Switch Team" },
    };

    [System.Serializable]
    public class CardSpec
    {
        public string uitkButtonName;
        public string label;
        [Tooltip("Card graphic for this button. If assigned, the sprite IS the card (tilt shader applies to it). If empty, a plain colored card is used.")]
        public Sprite sprite;
        [HideInInspector] public GameObject cardGo;
        [HideInInspector] public RectTransform rect;
        [HideInInspector] public bool visible;
    }

    LobbyUI _lobby;

    void Start()
    {
        _lobby = FindFirstObjectByType<LobbyUI>();
        if (_lobby == null) { Debug.LogError("[CardButtons] No LobbyUI in scene.", this); enabled = false; return; }

        EnsureCanvasSetup();
        BuildCards();
    }

    /// <summary>Forces the host canvas into a known-good state: Screen Space
    /// Overlay, sortingOrder above the lobby panel (0), and a 1920x1080
    /// CanvasScaler matching the title screen. A hand-created canvas without
    /// these made cards render at raw-pixel scale/positions — "sprites don't
    /// show" + "two buttons" (card somewhere else + UITK button visible).</summary>
    void EnsureCanvasSetup()
    {
        var canvas = GetComponentInParent<Canvas>();
        if (canvas == null)
        {
            // No canvas in parents — create one on this object.
            canvas = gameObject.AddComponent<Canvas>();
            Debug.LogWarning("[CardButtons] No Canvas in parents — created one on this object. Move this object under your CardButtonStuff canvas if you want a different hierarchy.", this);
        }
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 10; // above the lobby panel (sortingOrder 0)

        // The CARD layer object itself must be a RectTransform for the
        // ScreenPointToLocal conversion to work. A plain empty GameObject
        // created outside a canvas has a plain Transform (0,0) conversion
        // silently fails → every card stuck at canvas centre (the "sprites
        // don't show" bug).
        if (!(transform is RectTransform))
        {
            Debug.LogWarning("[CardButtons] This object had a plain Transform — added a RectTransform. (Cards were stuck at (0,0).)", this);
            DestroyImmediate(GetComponent<Transform>());
            gameObject.AddComponent<RectTransform>();
        }

        if (GetComponent<CanvasScaler>() == null)
        {
            var scaler = gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;
            Debug.Log("[CardButtons] Added CanvasScaler (1920x1080) to the card canvas.", this);
        }
    }

    void BuildCards()
    {
        foreach (var spec in cards)
        {
            // Card root: uGUI Image (sprite = card graphic) + TMP label + tilt
            // driver. raycastTarget = false everywhere → clicks fall through to
            // the UITK button beneath, which owns all logic.
            var go = new GameObject($"Card_{spec.label}", typeof(RectTransform), typeof(UGUIImage));
            var rect = go.GetComponent<RectTransform>();
            rect.SetParent(transform, false);

            var img = go.GetComponent<UGUIImage>();
            img.raycastTarget = false;

            // CARD GRAPHIC: the assigned sprite IS the card (like the logo).
            // The tilt shader bends it as one plane. The exact size is set
            // EVERY FRAME in LateUpdate to match the UITK button rect — this
            // sizeDelta is just a sane default for the first frame.
            if (spec.sprite != null)
            {
                img.sprite = spec.sprite;
                img.preserveAspect = true;
            }
            else
            {
                img.color = cardColor;
            }
            rect.sizeDelta = new Vector2(fallbackCardHeight * 4f, fallbackCardHeight);

            var tmpRect = new GameObject("Label", typeof(RectTransform)).GetComponent<RectTransform>();
            tmpRect.SetParent(rect, false);
            tmpRect.anchorMin = Vector2.zero; tmpRect.anchorMax = Vector2.one;
            tmpRect.sizeDelta = Vector2.zero;

            var text = tmpRect.gameObject.AddComponent<TMPro.TextMeshProUGUI>();
            text.text = spec.label;
            text.fontSize = 28;
            text.fontStyle = TMPro.FontStyles.Bold;
            text.alignment = TMPro.TextAlignmentOptions.Center;
            text.color = cardTextColor;
            text.raycastTarget = false;

            // Sprites with the label BAKED INTO the artwork don't need a TMP
            // label on top — it double-prints ("START" art + "Start" text).
            // Disable the label for sprite cards; fallback cards keep theirs.
            // Toggle with "Show Label On Sprite Cards" if a sprite lacks text.
            if (spec.sprite != null)
                text.gameObject.SetActive(showLabelOnSpriteCards);

            // Tilt: hover-gated wobble (OnlyNearCursor = wobble only while the
            // cursor is over/near the card — your spec).
            var tilt = go.AddComponent<TitleTiltDriver>();
            tilt.wobbleMode = TitleTiltDriver.WobbleMode.OnlyNearCursor;
            tilt.fov = tiltFov;
            tilt.maxLean = tiltMaxLean;
            tilt.wobblePower = tiltWobblePower;
            tilt.hoverSpeed = tiltHoverSpeed;
            tilt.followMouse = true;

            spec.cardGo = go;
            spec.rect = rect;
        }
    }

    /// <summary>Deactivates every card GameObject. Called when the lobby UI
    /// is gone (match started / lobby GameObject disabled) — the cards would
    /// otherwise freeze in their last visible state over the gameplay.</summary>
    void HideAllCards()
    {
        foreach (var spec in cards)
            if (spec.cardGo != null && spec.cardGo.activeSelf)
                spec.cardGo.SetActive(false);
    }

    void LateUpdate()
    {
        // TRACK + VISIBILITY: each card follows its UITK button's screen rect
        // (UITK layout stays the single source of truth for placement), and is
        // shown/hidden with the button's panel display state. Buttons with a
        // card sprite get their UITK visuals hidden (opacity 0) so the card IS
        // the button — no double visuals.
        //
        // LOBBY-GONE GUARD: when the match starts, the lobby GameObject is
        // disabled and rootVisualElement goes null. Early-returning here used
        // to FREEZE the cards on screen ("card shaders stay after start") —
        // a missing root means the lobby is closed, so HIDE every card.
        if (_lobby == null)
        {
            HideAllCards();
            return;
        }
        var doc = _lobby.GetComponent<UIDocument>();
        var root = doc != null ? doc.rootVisualElement : null;
        if (root == null)
        {
            HideAllCards();
            return;
        }

        foreach (var spec in cards)
        {
            if (spec.cardGo == null) continue;

            var btn = root.Q<UITKButton>(spec.uitkButtonName);
            if (btn == null) { if (spec.cardGo.activeSelf) spec.cardGo.SetActive(false); continue; }

            bool btnVisible = btn.resolvedStyle.display != DisplayStyle.None;
            if (spec.cardGo.activeSelf != btnVisible) spec.cardGo.SetActive(btnVisible);
            if (!btnVisible) continue;

            // Hide the UITK button's visuals if this card has its own sprite
            // (the card replaces the look). Plain fallback cards keep the
            // UITK button visible beneath (the card is smaller than the button).
            if (spec.sprite != null)
                _lobby.HideButtonVisuals(new List<string> { spec.uitkButtonName }, true);

            // UITK button world rect → screen point → this canvas' local space.
            // Screen Space Overlay ignores the camera: pass NULL, not Camera.main
            // (a null/hidden camera made the conversion return (0,0) — cards
            // stuck at canvas centre).
            // SIZE: match the card to the button's ACTUAL world rect every
            // frame (UITK layout is the source of truth). worldBound is in
            // SCREEN PIXELS but sizeDelta is in CANVAS UNITS — divide by the
            // canvas scaleFactor or the card renders at the wrong size
            // whenever the Game view resolution differs from the 1920x1080
            // reference (that was the "cards are too small" bug).
            Rect b = btn.worldBound;
            var canvas = GetComponentInParent<Canvas>();
            float canvasScale = canvas != null && canvas.scaleFactor > 0f ? canvas.scaleFactor : 1f;
            float scale = (spec.sprite != null ? cardScale : fallbackScale);
            float w = (b.width / canvasScale) * scale;
            float h = (b.height / canvasScale) * scale;
            spec.rect.sizeDelta = new Vector2(w, h);

            // HOVER TRIGGER: a scaled-up card overlaps its neighbours (e.g.
            // Start's card growing 29px into Quit's). Keep the tilt trigger at
            // BUTTON size so each card only responds to its own cursor zone:
            // per-edge growth = (cardW/H - buttonW/H) / 2 → shrink by that.
            var tilt = spec.cardGo.GetComponent<TitleTiltDriver>();
            if (tilt != null)
            {
                if (autoHoverShrink)
                {
                    float growX = Mathf.Max(0f, (w - b.width / canvasScale) * 0.5f);
                    float growY = Mathf.Max(0f, (h - b.height / canvasScale) * 0.5f);
                    tilt.hoverShrink = Mathf.Max(growX, growY);
                }
                // else: leave whatever hoverShrink is set in the Inspector
            }

            // POSITION: convert the button's screen-space center into this
            // canvas' local space. NOTE the Y-flip: UITK worldBound uses a
            // TOP-LEFT origin (web-style) while Unity screen coords are
            // BOTTOM-LEFT — passing the raw y mirrored the cards vertically
            // (buttons near the bottom of the screen placed cards near the
            // top). Convert: screen.x = b.center.x, screen.y = Screen.height - b.center.y.
            Vector2 center = new Vector2(b.center.x, Screen.height - b.center.y);
            Vector2 screenPoint = RectTransformUtility.WorldToScreenPoint(null, center);
            // WorldToScreenPoint(null, p) with a Vector2 is identity for
            // overlay canvases, but going through it keeps the path explicit.

            RectTransformUtility.ScreenPointToLocalPointInRectangle(
                transform as RectTransform, screenPoint, null, out var local);
            spec.rect.localPosition = local;

#if UNITY_EDITOR
            // CARD-ALIGN TRACE: every 2s, one line per card with sprite state
            // and positions. If sprites are "invisible", this says whether the
            // card is where the button is (alignment ok, visual issue) or
            // somewhere else (canvas setup issue).
            if (Time.frameCount % 120 == 0)
                Debug.Log($"[Card] {spec.label}: sprite={(spec.sprite != null ? spec.sprite.name : "NONE")} uitkCenter={center} cardLocal={local} cardActive={spec.cardGo.activeSelf} cardScale={spec.rect.lossyScale}", spec.cardGo);
#endif
        }
    }
}
