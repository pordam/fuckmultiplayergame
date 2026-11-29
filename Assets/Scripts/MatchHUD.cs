using Unity.Netcode;
using UnityEngine;
using UnityEngine.UI;
using TMPro;

/// <summary>
/// Minimal match HUD: countdown clock + team scores + winner banner.
/// Reads MatchManager's synced NetworkVariables — works on every machine.
/// SETUP: put on any scene object, assign the four TMP labels (create with
/// GameObject > UI > Text - TextMeshPro if you don't have them yet).
/// </summary>
public class MatchHUD : MonoBehaviour
{
    [Header("Labels (TMP)")]
    public TMP_Text clockText;
    public TMP_Text scoreAText;
    public TMP_Text scoreBText;
    public TMP_Text winnerText;

    [Header("Visibility")]
    [Tooltip("The Canvas rendering the scoreboard. Hidden in the lobby, shown during a match. Auto-found if left empty.")]
    public Canvas scoreboardCanvas;

    private void Awake()
    {
        // Auto-find the Canvas if not assigned (this component usually sits on
        // or under it).
        if (scoreboardCanvas == null)
            scoreboardCanvas = GetComponentInParent<Canvas>(true);
    }

    private void Start()
    {
        // RAYCAST DEFUSE: TMP/uGUI texts have raycastTarget=true by default —
        // a full-screen HUD label over the lobby buttons swallows their clicks
        // through the shared EventSystem (the "buttons dead after match" bug).
        foreach (var g in GetComponentsInChildren<UnityEngine.UI.Graphic>(true))
            g.raycastTarget = false;

        // WIRING AUDIT: unassigned labels made the HUD silently display nothing
        // (or stale designer-typed text) while the data layer reset correctly.
        // Say it loudly, once, with the exact fix. winnerText is OPTIONAL now
        // (the HUD no longer shows a winner banner).
        if (clockText == null || scoreAText == null || scoreBText == null)
            Debug.LogError($"[MatchHUD] Unassigned labels! clock={clockText != null} scoreA={scoreAText != null} scoreB={scoreBText != null} (winner banner removed — winnerText optional). " +
                           "Assign three TextMeshPro labels (GameObject > UI > Text - TextMeshPro) under a Canvas to the MatchHUD component — the HUD can only drive TMP texts, not UI Toolkit labels.", this);

        // GAME-PHASE VISIBILITY: scoreboard hidden in the lobby, shown during
        // a match. Driven by the same signals as the cat/spawner/lobby gates.
        // uGUI Note: toggle the Canvas COMPONENT (enabled), not the GameObject
        // — disabling the GameObject would stop this script's Update, which is
        // what re-shows it when the next match starts.
        if (GameManager.Instance != null)
        {
            GameManager.OnGameStarted += OnGameStarted;
            GameManager.OnGameReturned += OnGameReturned;
            Apply(GameManager.Instance.CurrentState.Value == GameState.Playing);
        }
    }

    private void OnDestroy()
    {
        GameManager.OnGameStarted -= OnGameStarted;
        GameManager.OnGameReturned -= OnGameReturned;
    }

    private void OnGameStarted() => Apply(true);
    private void OnGameReturned() => Apply(false);

    private void Apply(bool playing)
    {
        if (scoreboardCanvas == null) return;
        if (scoreboardCanvas.enabled != playing)
        {
            scoreboardCanvas.enabled = playing;
            Debug.Log($"[MatchHUD] Scoreboard {(playing ? "shown" : "hidden")} (match phase).", this);
        }
    }

    private int _lastClock = -1;
    private int _lastA = -1;
    private int _lastB = -1;

    private void Update()
    {
        var m = MatchManager.Instance;
        if (m == null) return;

#if UNITY_EDITOR
        // RESET-TRACE: which instance does the HUD read, and what does it see?
        if (Time.frameCount % 600 == 10) // every ~10s — reset-trace (was too spammy)
            Debug.Log($"[MatchHUD] reads id={m.GetInstanceID()} '{m.name}' A={m.ScoreA.Value} B={m.ScoreB.Value} T={m.TimeLeft.Value} phase={m.Phase.Value}", this);
#endif

        int t = m.TimeLeft.Value;
        if (clockText != null && t != _lastClock)
        {
            _lastClock = t;
            clockText.text = $"{t / 60}:{t % 60:00}"; // write only on change — per-frame TMP writes leak font-atlas memory
        }

        if (scoreAText != null && m.ScoreA.Value != _lastA)
        {
            _lastA = m.ScoreA.Value;
            scoreAText.text = $"{m.ScoreA.Value}"; // score only — the label's colour/position says which team
        }

        if (scoreBText != null && m.ScoreB.Value != _lastB)
        {
            _lastB = m.ScoreB.Value;
            scoreBText.text = $"{m.ScoreB.Value}";
        }

        // WINNER BANNER REMOVED: you have a separate plan for the end-of-match
        // reveal, so the HUD no longer drives a winnerText. The field is kept
        // (harmless) so existing scene references don't break — it is simply
        // never touched. If you want it fully gone later, delete the field and
        // unassign the label in the scene.
    }
}
