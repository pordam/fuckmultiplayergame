using UnityEngine;
using UnityEngine.UI;

// Builds the Crumb Rumble title screen: a Screen Space Overlay canvas with
// the logo image + TitleTiltDriver. Create it via the editor menu
// (Tools > Crumb Rumble > Create Title Screen), which also assigns the logo.
//
// FLOW: title (logo + "click to start") â†’ lobby. Any click or keypress
// dismisses the title. The lobby UI GameObject and the scoreboard canvas are
// hidden while the title is up (found by type at runtime, no scene wiring
// needed) and re-enabled on dismissal.
public class TitleScreen : MonoBehaviour
{
    [SerializeField] Sprite logoSprite;
    [Tooltip("Logo height in canvas units (1920x1080 reference space). Width keeps the sprite's aspect.")]
    [SerializeField] float logoHeight = 260f;
    [Tooltip("'Click to start' label pulse speed (cycles per second).")]
    [SerializeField] float pulseSpeed = 2f;

    [Header("Click To Start")]
    [Tooltip("Text shown below the logo. Leave empty for the default 'CLICK TO START'.")]
    [SerializeField] string clickToStartText = "CLICK TO START";
    [Tooltip("Font size of the prompt.")]
    [SerializeField] float clickToStartFontSize = 40f;
    [Tooltip("Prompt box size (width, height) in canvas units.")]
    [SerializeField] Vector2 clickToStartSize = new Vector2(600f, 60f);
    [Tooltip("Prompt position relative to the canvas centre (Y is negative = below the logo).")]
    [SerializeField] Vector2 clickToStartPosition = new Vector2(0f, -120f);
    [Tooltip("Prompt base colour. Alpha pulses automatically.")]
    [SerializeField] Color clickToStartColor = Color.white;

    [Header("Cat Pan (on dismiss)")]
    [Tooltip("GameObject the lobby camera pans to on dismiss (an empty with a nice view position). If empty, pans to the cat.")]
    [SerializeField] GameObject panTarget;
    [Tooltip("Seconds the lobby camera takes to pan to the target.")]
    [SerializeField] float panDuration = 2.5f;
    [Tooltip("Seconds to hold on the target after arriving. 0 = stay until the match starts.")]
    [SerializeField] float catHoldDuration = 2f;
    [Tooltip("Height offset above the cat the camera looks at (cat pivot is low). Only used when panning to the cat.")]
    [SerializeField] float catLookHeight = 0.3f;

    Canvas _canvas;
    TMPro.TMP_Text _clickToStart;
    bool _dismissed;
    bool _panning;

    void Start()
    {
        // GAME SETTINGS BOOT: FPS cap (144, no VSync = low input latency) +
        // saved mouse sensitivity pushed to any already-live camera rigs.
        GameSettings.ApplyFpsCap();
        GameSettings.SetSensitivity(GameSettings.Sensitivity);

        var canvas = GetComponent<Canvas>();
        if (canvas == null)
        {
            canvas = gameObject.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        }
        if (GetComponent<CanvasScaler>() == null)
        {
            var scaler = gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;
        }

        // Title renders above everything (lobby + HUD overlays are on lower
        // canvas sort orders / panels).
        canvas.sortingOrder = 100;
        _canvas = canvas;

        var title = transform.Find("Logo") as RectTransform;
        if (title == null)
        {
            var go = new GameObject("Logo", typeof(RectTransform), typeof(Image));
            title = go.GetComponent<RectTransform>();
            title.SetParent(transform, false);
        }

        var img = title.GetComponent<Image>();
        if (img == null) img = title.gameObject.AddComponent<Image>();
        if (logoSprite != null) img.sprite = logoSprite;
        img.raycastTarget = false;
        img.preserveAspect = true;

        // size: height fixed, width from the sprite's aspect (fallback 2.3:1)
        float aspect = logoSprite != null ? (float)logoSprite.rect.width / logoSprite.rect.height : 2.3f;
        title.anchorMin = title.anchorMax = title.pivot = new Vector2(0.5f, 0.5f);
        title.sizeDelta = new Vector2(logoHeight * aspect, logoHeight);
        title.anchoredPosition = new Vector2(0f, 60f);   // slightly above centre, room for buttons below

        if (title.GetComponent<TitleTiltDriver>() == null)
            title.gameObject.AddComponent<TitleTiltDriver>();

        // "CLICK TO START" prompt
        var existingPrompt = transform.Find("ClickToStart");
        _clickToStart = existingPrompt != null
            ? existingPrompt.GetComponent<TMPro.TMP_Text>()
            : CreateClickToStart();

        // HIDE the lobby while the title is up. Found by type â€” no scene wiring.
        SetLobbyVisible(false);
    }

    TMPro.TMP_Text CreateClickToStart()
    {
        var go = new GameObject("ClickToStart", typeof(RectTransform));
        var rect = go.GetComponent<RectTransform>();
        rect.SetParent(transform, false);
        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
        rect.sizeDelta = clickToStartSize;
        rect.anchoredPosition = clickToStartPosition;

        var text = go.AddComponent<TMPro.TextMeshProUGUI>();
        text.text = string.IsNullOrEmpty(clickToStartText) ? "CLICK TO START" : clickToStartText;
        text.fontSize = clickToStartFontSize;
        text.fontStyle = TMPro.FontStyles.Bold;
        text.alignment = TMPro.TextAlignmentOptions.Center;
        text.color = clickToStartColor;
        text.raycastTarget = false;
        return text;
    }

    void Update()
    {
        if (_dismissed) return;

        // Pulse the prompt.
        if (_clickToStart != null)
        {
            float a = 0.45f + 0.55f * (0.5f + 0.5f * Mathf.Sin(Time.unscaledTime * pulseSpeed * Mathf.PI * 2f));
            var c = _clickToStart.color; c.a = a; _clickToStart.color = c;
        }

        // Any click or key dismisses. (GetMouseButton/KeyDown = engine layer,
        // immune to UI overlay routing â€” the lesson from the lobby buttons.)
        if (Input.GetMouseButtonDown(0) || Input.GetMouseButtonDown(1) || Input.anyKeyDown)
            Dismiss();
    }

    void Dismiss()
    {
        _dismissed = true;
        SfxManager.Play(SfxManager.SfxId.TitleStart); // press-to-start click - assign clip in Inspector
        _canvas.enabled = false; // title off (component toggle â€” GameObject keeps running, harmless)
        SetLobbyVisible(true);
        StartCoroutine(CatPanSequence());
    }

    /// <summary>Pan sequence on dismiss: lobby camera eases to the target (a
    /// dedicated "CameraTarget" GameObject, or the cat if none is assigned) and
    /// STAYS there â€” no return pan. The lobby camera remains on the target view
    /// until the match starts (gameplay rig takes over at that point anyway).
    /// The lobby UI is up and clickable during the whole sequence.</summary>
    System.Collections.IEnumerator CatPanSequence()
    {
        _panning = true;

        var lobbyCam = FindFirstObjectByType<LobbyCameraSwitch>(FindObjectsInactive.Include);
        Transform camT = null;
        if (lobbyCam != null && lobbyCam.lobbyCamera != null)
        {
            lobbyCam.lobbyCamera.SetActive(true);
            camT = lobbyCam.lobbyCamera.transform;
        }
        if (camT == null)
        {
            var cam = Camera.main;
            if (cam != null) camT = cam.transform;
        }
        if (camT == null) { _panning = false; yield break; }

        Vector3 startPos = camT.position;
        Quaternion startRot = camT.rotation;

        // Target view: explicit panTarget GameObject if assigned; otherwise the cat.
        Vector3 lookAt;
        Vector3 camGoal;
        if (panTarget != null)
        {
            camGoal = panTarget.transform.position;
            lookAt = panTarget.transform.position + panTarget.transform.forward * 2f; // look where the target "faces"
        }
        else
        {
            var cat = FindFirstObjectByType<CatAI>(FindObjectsInactive.Include);
            if (cat == null) { _panning = false; yield break; }
            lookAt = cat.transform.position + Vector3.up * catLookHeight;
            camGoal = lookAt + new Vector3(0.6f, 0.7f, -1.2f);
        }

        // Ease out â€” fast start, gentle arrival.
        float t = 0f;
        while (t < 1f)
        {
            t += Time.unscaledDeltaTime / Mathf.Max(0.01f, panDuration);
            float k = 1f - Mathf.Pow(1f - Mathf.Clamp01(t), 3f); // easeOutCubic
            camT.position = Vector3.Lerp(startPos, camGoal, k);
            camT.rotation = Quaternion.Slerp(startRot, Quaternion.LookRotation(lookAt - camT.position), k);
            yield return null;
        }

        // Hold on the target (0 = stay here permanently until match start).
        if (catHoldDuration > 0f)
            yield return new WaitForSecondsRealtime(catHoldDuration);

        _panning = false;
    }

    /// <summary>Show/hide the lobby UI GameObject while the title is up.
    /// Found by type at runtime â€” survives scene edits without wiring.</summary>
    void SetLobbyVisible(bool visible)
    {
        var lobby = FindFirstObjectByType<LobbyUI>(FindObjectsInactive.Include);
        if (lobby != null) lobby.gameObject.SetActive(visible);

        // Scoreboard canvas too (it's shown/hidden by match phase, but the
        // title comes before any phase decision â€” force it off under the title).
        var hud = FindFirstObjectByType<MatchHUD>(FindObjectsInactive.Include);
        if (hud != null)
        {
            var canvas = hud.GetComponentInParent<Canvas>(true);
            if (canvas != null) canvas.enabled = !visible ? canvas.enabled : false;
            if (visible) canvas.enabled = false; // title always hides scoreboard
        }
    }
}



