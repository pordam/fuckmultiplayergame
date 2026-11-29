using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

/// <summary>
/// Handles lobby UI element visibility, input events, and display state.
/// </summary>
public class LobbyUI : MonoBehaviour
{
    public event Action HostClicked;
    public event Action JoinClicked;
    public event Action StartClicked;
    public event Action LeaveClicked;
    public event Action QuitClicked;
    public event Action ShuffleClicked;
    public event Action SwitchTeamClicked;

    public string JoinCode { get; private set; } = "";

    private Button _hostBtn, _joinBtn, _startBtn, _leaveBtn, _quitBtn, _copyBtn;
    private Button _shuffleBtn, _switchTeamBtn;
    private Label _redTeamLabel, _blueTeamLabel;
    private TextField _joinCodeField;
    private Label _statusLabel;

    private string _currentJoinCode;
    private VisualElement _boundRoot; // the tree currently bound (fresh tree = rebind)

    private static readonly Color32 Green = new Color32(117, 255, 81, 255);
    private static readonly Color32 Red = new Color32(220, 80, 80, 255);
    private static readonly Color32 DarkText = new Color32(8, 8, 14, 255);
    private static readonly Color32 LightText = new Color32(240, 240, 248, 255);

    private void Start()
    {
        // Element binding must wait for the UIDocument's visual tree.
        StartCoroutine(BindWhenReady());
    }

    private void OnEnable()
    {
        StartCoroutine(BindWhenReady());
    }

    private System.Collections.IEnumerator BindWhenReady()
    {
        var doc = GetComponent<UIDocument>();
        waitedFrames = 0;

        // CRITICAL: yield a frame FIRST. On re-activation, this coroutine's
        // first MoveNext runs before UIDocument.OnEnable rebuilds the tree —
        // rootVisualElement still points at the OLD DETACHED tree at that
        // moment (non-null! Bind happily wired handlers onto the dead tree,
        // which is why every "rebind" strategy failed). One frame lets the
        // UIDocument release the old root and build a fresh one.

        yield return null;

        // Then wait for a FRESH tree that is ATTACHED TO A LIVE PANEL.
        // A detached/stale root has panel == null — that's the tell.
        while (doc == null || doc.rootVisualElement == null
               || doc.rootVisualElement.panel == null
               || doc.rootVisualElement.Q<Button>("start-btn") == null)
        {
            if (doc == null) doc = GetComponent<UIDocument>();
            waitedFrames++;
            yield return null;
        }

        Debug.Log($"[LobbyUI] Live panel tree ready (waited {waitedFrames} frame(s) after re-activation) — binding", this);
        Bind();
    }

    private int waitedFrames;

    private void Bind()
    {
        var doc = GetComponent<UIDocument>();
        var root = doc.rootVisualElement;

        // DOUBLE-BIND GUARD: only skip if THIS tree is already bound. Track the
        // bound root itself — a fresh tree (post UIDocument re-enable) always
        // differs from the cached one, so it rebinds; a duplicate coroutine on
        // the same tree (Start + OnEnable on first load) is skipped.
        if (_boundRoot == root) return;
        _boundRoot = root;

        _hostBtn = root.Q<Button>("host-btn");
        _joinBtn = root.Q<Button>("join-btn");
        _startBtn = root.Q<Button>("start-btn");
        _leaveBtn = root.Q<Button>("leave-btn");
        _quitBtn = root.Q<Button>("quit-btn");
        _copyBtn = root.Q<Button>("copy-btn");
        _joinCodeField = root.Q<TextField>("join-code-field");
        _statusLabel = root.Q<Label>("status-label");

        // TEAM UI (optional elements — warn once if missing from the UXML).
        _shuffleBtn = root.Q<Button>("shuffle-btn");
        _switchTeamBtn = root.Q<Button>("switch-team-btn");
        _redTeamLabel = root.Q<Label>("red-team-label");
        _blueTeamLabel = root.Q<Label>("blue-team-label");
        if (_shuffleBtn == null || _switchTeamBtn == null || _redTeamLabel == null || _blueTeamLabel == null)
            Debug.LogWarning("[LobbyUI] Team UI elements missing from UXML — expected: shuffle-btn, switch-team-btn, red-team-label, blue-team-label. Add them to the lobby UXML for team selection.", this);

        // DEBUG: full pointer lifecycle probes — DOWN/UP/CANCEL/CLICK with the
        // TARGET and CAPTURE OWNER of each event. A Button fires `clicked` only
        // if the same element receives DOWN and UP; a stuck pointer capture
        // (from an element pressed during the match-end transition) routes UP
        // elsewhere and `clicked` never fires. These logs separate stuck
        // capture / lost UP / position mismatch / wrong element.
        var panelForProbe = root.panel;
        string Cap(int id) => panelForProbe != null
            ? (panelForProbe.GetCapturingElement(id) is VisualElement ve ? ve.name : (panelForProbe.GetCapturingElement(id) != null ? "non-visual" : "none"))
            : "no-panel";

        root.RegisterCallback<PointerDownEvent>(e =>
        {
            var t = e.target as VisualElement;
            Debug.Log($"[Probe] DOWN target={(t != null ? t.name : "?")} pos={e.position} capture={Cap(e.pointerId)}", this);
        }, TrickleDown.TrickleDown);

        root.RegisterCallback<PointerUpEvent>(e =>
        {
            var t = e.target as VisualElement;
            Debug.Log($"[Probe] UP   target={(t != null ? t.name : "?")} pos={e.position} capture={Cap(e.pointerId)}", this);
        }, TrickleDown.TrickleDown);

        root.RegisterCallback<PointerCancelEvent>(e =>
            Debug.Log("[Probe] CANCEL", this), TrickleDown.TrickleDown);

        root.RegisterCallback<ClickEvent>(e =>
        {
            var t = e.target as VisualElement;
            Debug.Log($"[Probe] CLICK target={(t != null ? t.name : "?")}", this);
        }, TrickleDown.TrickleDown);

        // Capture owner snapshot right after show (stuck capture from match end?).
        if (panelForProbe != null)
        {
            var capEl = panelForProbe.GetCapturingElement(UnityEngine.UIElements.PointerId.mousePointerId);
            var capName = capEl is VisualElement cve ? cve.name : (capEl != null ? "non-visual" : "none");
            Debug.Log($"[LobbyUI] Mouse capture owner right after show: {capName}", this);
        }

        // PANEL-LEVEL PROBE: events on the panel's own root (above all docs on
        // the shared panel). Comparing PANEL vs LOBBY root reception separates:
        //   PANEL logs + LOBBY silent        → lobby tree detached from panel
        //   PANEL logs, target NOT a lobby el → something else wins the pick
        //   both silent                        → panel input routing dead
        if (panelForProbe != null)
        {
            var pvt = panelForProbe.visualTree;
            pvt.RegisterCallback<PointerDownEvent>(e =>
            {
                var t = e.target as VisualElement;
                Debug.Log($"[Probe] PANEL DOWN target={(t != null ? t.name : "?")} pos={e.position}", this);
            }, TrickleDown.TrickleDown);

            // HANDLER AUDIT: PanelEventHandler/PanelRaycaster are the hidden
            // objects connecting this panel to the EventSystem. Zero or
            // disabled handlers after the cycle = panel-level registration bug.
            var handlers = FindObjectsByType<UnityEngine.UIElements.PanelEventHandler>(
                FindObjectsInactive.Include, FindObjectsSortMode.None);
            var raycasters = FindObjectsByType<UnityEngine.UIElements.PanelRaycaster>(
                FindObjectsInactive.Include, FindObjectsSortMode.None);
            var hInfo = new System.Text.StringBuilder();
            foreach (var h in handlers)
                hInfo.Append($"  [{h.name}] enabled={h.enabled} activeInHierarchy={h.gameObject.activeInHierarchy}\n");
            foreach (var r in raycasters)
                hInfo.Append($"  [raycaster {r.name}] enabled={r.enabled} activeInHierarchy={r.gameObject.activeInHierarchy}\n");
            Debug.Log($"[LobbyUI] Panel input objects: {handlers.Length} handler(s), {raycasters.Length} raycaster(s):\n{hInfo}", this);
        }

        if (_hostBtn != null) _hostBtn.clicked += () => { Debug.Log("[LobbyUI] HOST clicked"); HostClicked?.Invoke(); };
        if (_joinBtn != null) _joinBtn.clicked += () => { Debug.Log("[LobbyUI] JOIN clicked"); JoinClicked?.Invoke(); };
        if (_startBtn != null) _startBtn.clicked += () => { Debug.Log("[LobbyUI] START clicked"); StartClicked?.Invoke(); };
        if (_leaveBtn != null) _leaveBtn.clicked += () => { Debug.Log("[LobbyUI] LEAVE clicked"); LeaveClicked?.Invoke(); };
        if (_quitBtn != null) _quitBtn.clicked += () => { Debug.Log("[LobbyUI] QUIT clicked"); QuitClicked?.Invoke(); };
        if (_copyBtn != null) _copyBtn.clicked += () => GUIUtility.systemCopyBuffer = _currentJoinCode;

        if (_shuffleBtn != null) _shuffleBtn.clicked += () => { Debug.Log("[LobbyUI] SHUFFLE clicked"); ShuffleClicked?.Invoke(); };
        if (_switchTeamBtn != null) _switchTeamBtn.clicked += () => { Debug.Log("[LobbyUI] SWITCH TEAM clicked"); SwitchTeamClicked?.Invoke(); };

        if (_joinCodeField != null)
            _joinCodeField.RegisterValueChangedCallback(e => JoinCode = e.newValue);

        // RE-APPLY the remembered panel state (never blanket SetIdle — a
        // SetHosting/SetClient that arrived while hidden would be overridden).
        switch (_panelState)
        {
            case PanelState.Hosting: SetHosting(_currentJoinCode); break;
            case PanelState.Client: SetClient(); break;
            default: SetIdle(); break;
        }

        // SUSPECT A FIX (input layer): if the UI input module's actions were
        // disabled/unassigned during the match (player spawn/despawn cycles
        // touching a shared actions asset), pointer events never reach ANY UI
        // — buttons render, clicks do nothing. Re-enable the UI action map.
        var module = FindFirstObjectByType<UnityEngine.InputSystem.UI.InputSystemUIInputModule>();
        if (module != null)
        {
            if (module.actionsAsset == null)
            {
                module.AssignDefaultActions();
                Debug.LogWarning("[LobbyUI] Input module had NO actions asset — assigned defaults. If this fires repeatedly, set the Actions Asset explicitly in the Inspector.", this);
            }
            var uiMap = module.actionsAsset != null ? module.actionsAsset.FindActionMap("UI") : null;
            if (uiMap != null && !uiMap.enabled)
            {
                uiMap.Enable();
                Debug.Log("[LobbyUI] UI action map was DISABLED — re-enabled. (This was the dead-buttons cause.)", this);
            }
            // DIAGNOSTIC: state of the input chain after every bind.
            Debug.Log($"[LobbyUI] Input chain: module.enabled={module.enabled}, actionsAsset={(module.actionsAsset != null ? "assigned" : "NULL")}, uiMap.enabled={(uiMap != null ? uiMap.enabled.ToString() : "no map")}, EventSystem.current={(UnityEngine.EventSystems.EventSystem.current != null ? UnityEngine.EventSystems.EventSystem.current.name : "NONE")}", this);
        }
        else
        {
            Debug.LogError("[LobbyUI] NO InputSystemUIInputModule found in scene — pointer input cannot work at all!", this);
        }

        // SUSPECT B DIAGNOSTIC: F1 picks what the panel thinks is under the
        // mouse. If it logs the pause root / "nothing" instead of a lobby
        // button, an invisible element is on top (pickingMode problem).
        StartCoroutine(PickerDiagnostic());
    }

    private System.Collections.IEnumerator PickerDiagnostic()
    {
        // wait a few frames so the tree settles, then arm F1 for 10 seconds
        yield return new WaitForSeconds(1f);
        float until = Time.time + 10f;
        while (Time.time < until)
        {
            if (UnityEngine.InputSystem.Keyboard.current != null &&
                UnityEngine.InputSystem.Keyboard.current.f1Key.wasPressedThisFrame)
            {
                var panel = GetComponent<UIDocument>().rootVisualElement.panel;
                var mouse = UnityEngine.InputSystem.Mouse.current.position.ReadValue();
                var panelPos = UnityEngine.UIElements.RuntimePanelUtils.ScreenToPanel(
                    panel, new Vector2(mouse.x, Screen.height - mouse.y));
                var hit = panel.Pick(panelPos);
                Debug.Log($"[LobbyUI] F1 pick under mouse: {(hit != null ? $"{hit.name} ({hit.GetType().Name})" : "NOTHING — no element there")}", this);
            }
            yield return null;
        }
    }

    /// <summary>Hides the VISUALS of the given UITK buttons while keeping
    /// them fully clickable. The uGUI card layer sits on top with
    /// raycastTarget=false and passes clicks through; the button still needs
    /// to exist as a hit target — so we use opacity 0, NOT display:none
    /// (display:none removes the element and its hit box entirely).
    /// Called by LobbyCardButtons when cards cover the buttons.</summary>
    public void HideButtonVisuals(List<string> buttonNames, bool hide)
    {
        if (_boundRoot == null) return;
        foreach (var name in buttonNames)
        {
            var btn = _boundRoot.Q<Button>(name);
            if (btn == null) continue;
            btn.style.opacity = hide ? 0f : 1f;
        }
    }

    /// <summary>Show/hide the lobby by toggling the WHOLE GameObject. This is
    /// the most complete reset possible short of a scene reload: the UIDocument,
    /// its panel input registration (PanelEventHandler/PanelRaycaster — the
    /// components that connect UITK input to the EventSystem), and the visual
    /// tree all re-initialize from zero. Disabling only the UIDocument component
    /// proved insufficient (panel input registration survives broken).
    ///
    /// The desired panel state (Idle/Hosting/Client) is remembered and re-applied
    /// by Bind when the fresh tree comes up — SetIdle-in-Bind would otherwise
    /// override a SetHosting/SetClient that arrived while hidden.</summary>
    public void SetVisible(bool visible)
    {
        gameObject.SetActive(visible);
    }

    public void SetIdle()
    {
        _panelState = PanelState.Idle;
        Show(_hostBtn); Show(_joinBtn); Show(_joinCodeField); Show(_quitBtn); Show(_startBtn);
        Hide(_leaveBtn); Hide(_copyBtn);
        if (_hostBtn != null) { _hostBtn.style.backgroundColor = new StyleColor(Red); _hostBtn.style.color = new StyleColor(LightText); _hostBtn.text = "Host"; }
        if (_statusLabel != null) _statusLabel.text = "Not hosting";
    }

    public void SetHosting(string joinCode)
    {
        _panelState = PanelState.Hosting;
        _currentJoinCode = joinCode;
        Show(_hostBtn); Show(_startBtn); Show(_quitBtn); Show(_copyBtn);
        Hide(_joinBtn); Hide(_joinCodeField); Hide(_leaveBtn);
        if (_hostBtn != null) { _hostBtn.style.backgroundColor = new StyleColor(Green); _hostBtn.style.color = new StyleColor(DarkText); _hostBtn.text = "Leave"; }
        if (_statusLabel != null) _statusLabel.text = $"Join code: {joinCode}";
    }

    public void SetClient()
    {
        _panelState = PanelState.Client;
        Show(_leaveBtn); Show(_quitBtn);
        Hide(_hostBtn); Hide(_joinBtn); Hide(_joinCodeField); Hide(_startBtn); Hide(_copyBtn);
        if (_statusLabel != null) _statusLabel.text = "Connected to host";
    }

    /// <summary>Updates the RED/BLUE team roster labels from server-synced
    /// team data. Called by TeamManager whenever any team assignment changes.
    /// yourName is highlighted so players spot themselves at a glance.</summary>
    public void UpdateTeamRosters(string redNames, string blueNames, string yourName)
    {
        // PLAYER NAMES ONLY: the labels show just the member names (e.g.
        // "P1"), no "RED TEAM"/"BLUE TEAM" heading baked into the text —
        // the label's position/design already communicates the team. Text
        // is white for both teams per the UI design.
        if (_redTeamLabel != null)
        {
            _redTeamLabel.text = redNames;
            _redTeamLabel.style.color = new StyleColor(Color.white);
            _redTeamLabel.style.whiteSpace = WhiteSpace.Normal;
        }
        if (_blueTeamLabel != null)
        {
            _blueTeamLabel.text = blueNames;
            _blueTeamLabel.style.color = new StyleColor(Color.white);
            _blueTeamLabel.style.whiteSpace = WhiteSpace.Normal;
        }
    }

    /// <summary>Show/hide the team selection block (rosters + Shuffle/Switch
    /// buttons). Visible only in the lobby, never during a match.</summary>
    public void SetTeamUIVisible(bool visible)
    {
        var display = visible ? DisplayStyle.Flex : DisplayStyle.None;
        if (_shuffleBtn != null) _shuffleBtn.style.display = display;
        if (_switchTeamBtn != null) _switchTeamBtn.style.display = display;
        if (_redTeamLabel != null) _redTeamLabel.style.display = display;
        if (_blueTeamLabel != null) _blueTeamLabel.style.display = display;
    }

    private enum PanelState { Idle, Hosting, Client }
    private PanelState _panelState = PanelState.Idle;
    private string _pendingHostingCode;

    private void Show(VisualElement el) { if (el != null) el.style.display = DisplayStyle.Flex; }
    private void Hide(VisualElement el) { if (el != null) el.style.display = DisplayStyle.None; }
}
