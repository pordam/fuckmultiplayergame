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
        // first MoveNext runs before UIDocument.OnEnable rebuilds the tree â€”
        // rootVisualElement still points at the OLD DETACHED tree at that
        // moment (non-null! Bind happily wired handlers onto the dead tree,
        // which is why every "rebind" strategy failed). One frame lets the
        // UIDocument release the old root and build a fresh one.

        yield return null;

        // Then wait for a FRESH tree that is ATTACHED TO A LIVE PANEL.
        // A detached/stale root has panel == null â€” that's the tell.
        while (doc == null || doc.rootVisualElement == null
               || doc.rootVisualElement.panel == null
               || doc.rootVisualElement.Q<Button>("start-btn") == null)
        {
            if (doc == null) doc = GetComponent<UIDocument>();
            waitedFrames++;
            yield return null;
        }

        Bind();
    }

    private int waitedFrames;

    private void Bind()
    {
        var doc = GetComponent<UIDocument>();
        var root = doc.rootVisualElement;

        // DOUBLE-BIND GUARD: only skip if THIS tree is already bound. Track the
        // bound root itself â€” a fresh tree (post UIDocument re-enable) always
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

        // TEAM UI (optional elements â€” warn once if missing from the UXML).
        _shuffleBtn = root.Q<Button>("shuffle-btn");
        _switchTeamBtn = root.Q<Button>("switch-team-btn");
        _redTeamLabel = root.Q<Label>("red-team-label");
        _blueTeamLabel = root.Q<Label>("blue-team-label");
        if (_shuffleBtn == null || _switchTeamBtn == null || _redTeamLabel == null || _blueTeamLabel == null)
            Debug.LogWarning("[LobbyUI] Team UI elements missing from UXML â€” expected: shuffle-btn, switch-team-btn, red-team-label, blue-team-label. Add them to the lobby UXML for team selection.", this);

        if (_hostBtn != null) _hostBtn.clicked += () => { SfxManager.Play(SfxManager.SfxId.UIClick); HostClicked?.Invoke(); };
        if (_joinBtn != null) _joinBtn.clicked += () => { SfxManager.Play(SfxManager.SfxId.UIClick); JoinClicked?.Invoke(); };
        if (_startBtn != null) _startBtn.clicked += () => { SfxManager.Play(SfxManager.SfxId.UIClick); StartClicked?.Invoke(); };
        if (_leaveBtn != null) _leaveBtn.clicked += () => { SfxManager.Play(SfxManager.SfxId.UIClick); LeaveClicked?.Invoke(); };
        if (_quitBtn != null) _quitBtn.clicked += () => { SfxManager.Play(SfxManager.SfxId.UIClick); QuitClicked?.Invoke(); };
        if (_copyBtn != null) _copyBtn.clicked += () => GUIUtility.systemCopyBuffer = _currentJoinCode;

        if (_shuffleBtn != null) _shuffleBtn.clicked += () => { SfxManager.Play(SfxManager.SfxId.UIClick); ShuffleClicked?.Invoke(); };
        if (_switchTeamBtn != null) _switchTeamBtn.clicked += () => { SfxManager.Play(SfxManager.SfxId.UIClick); SwitchTeamClicked?.Invoke(); };

        if (_joinCodeField != null)
            _joinCodeField.RegisterValueChangedCallback(e => JoinCode = e.newValue);

        // RE-APPLY the remembered panel state (never blanket SetIdle â€” a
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
        // â€” buttons render, clicks do nothing. Re-enable the UI action map.
        var module = FindFirstObjectByType<UnityEngine.InputSystem.UI.InputSystemUIInputModule>();
        if (module != null)
        {
            if (module.actionsAsset == null)
            {
                module.AssignDefaultActions();
                Debug.LogWarning("[LobbyUI] Input module had NO actions asset â€” assigned defaults. If this fires repeatedly, set the Actions Asset explicitly in the Inspector.", this);
            }
            var uiMap = module.actionsAsset != null ? module.actionsAsset.FindActionMap("UI") : null;
            if (uiMap != null && !uiMap.enabled)
            {
                uiMap.Enable();
            }
        }
        else
        {
            Debug.LogError("[LobbyUI] NO InputSystemUIInputModule found in scene â€” pointer input cannot work at all!", this);
        }
    }

    /// <summary>Hides the VISUALS of the given UITK buttons while keeping
    /// them fully clickable. The uGUI card layer sits on top with
    /// raycastTarget=false and passes clicks through; the button still needs
    /// to exist as a hit target â€” so we use opacity 0, NOT display:none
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
    /// its panel input registration (PanelEventHandler/PanelRaycaster â€” the
    /// components that connect UITK input to the EventSystem), and the visual
    /// tree all re-initialize from zero. Disabling only the UIDocument component
    /// proved insufficient (panel input registration survives broken).
    ///
    /// The desired panel state (Idle/Hosting/Client) is remembered and re-applied
    /// by Bind when the fresh tree comes up â€” SetIdle-in-Bind would otherwise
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
        // "P1"), no "RED TEAM"/"BLUE TEAM" heading baked into the text â€”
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



