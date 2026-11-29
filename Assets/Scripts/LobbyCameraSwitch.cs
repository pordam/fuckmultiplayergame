using UnityEngine;

/// <summary>
/// LOBBY CAMERA SWITCH — a dedicated, plain lobby camera (no Cinemachine)
/// that owns the screen whenever the match is not Playing.
///
/// WHY: the lobby UI's pointer hit-testing lives on the camera that gameplay
/// keeps mutating (Cinemachine blends, the aim-FOV zoom, lens writes). Any
/// mid-match camera state can desync UITK pointer mapping from what's
/// rendered — buttons appear dead. A dedicated lobby camera means the
/// lobby's visual/projection state is never touched by gameplay systems.
///
/// SETUP:
///   1. Create a Camera object named "LobbyCamera" — position it for a nice
///      view of the house (NO Cinemachine components, plain Camera only).
///      Make sure it has an AudioListener ONLY if the gameplay camera doesn't
///      (never two active listeners).
///   2. Add this component to any persistent object (the LobbyUI object works).
///   3. Assign lobbyCamera + gameplayCamera (the ThirdPersonCam FreeLook rig
///      root — disabling it disables the whole rig including its camera).
/// </summary>
public class LobbyCameraSwitch : MonoBehaviour
{
    [Header("Cameras")]
    [Tooltip("Plain Camera object shown in the lobby.")]
    public GameObject lobbyCamera;
    [Tooltip("The gameplay camera rig root (ThirdPersonCam GameObject). Disabled during the lobby.")]
    public GameObject gameplayCamera;

    private void Start()
    {
        GameManager.OnGameStarted += OnGameStarted;
        GameManager.OnGameReturned += OnGameReturned;

        // Initial state: lobby if the match isn't already running (fresh join,
        // scene reload mid-session, etc.).
        var gm = GameManager.Instance;
        Apply(gm != null && gm.CurrentState.Value == GameState.Playing);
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
        if (lobbyCamera == null || gameplayCamera == null) return;
        lobbyCamera.SetActive(!playing);
        gameplayCamera.SetActive(playing);
    }

    private bool _enforce;

    private void Update()
    {
        // BUILD-ONLY STUCK-CAMERA FIX: the lobby camera (depth 0) beats the
        // gameplay rigs (depth -1) whenever both are active, so ANY code path
        // that re-enables it during a match (the title screen's pan coroutine
        // calling SetActive(true), a stray scene edit, a race) freezes the
        // view on the lobby while the match runs perfectly underneath — the
        // exported build showed exactly this while Editor testing didn't.
        // Enforce the phase state every frame: set-active calls on inactive
        // objects are nearly free, and this makes the camera state a pure
        // function of GameManager state — no ordering races possible.
        var gm = GameManager.Instance;
        bool playing = gm != null && gm.CurrentState.Value == GameState.Playing;
        bool wantLobbyOn = !playing;

        if (lobbyCamera != null && lobbyCamera.activeSelf != wantLobbyOn)
            lobbyCamera.SetActive(wantLobbyOn);
        if (gameplayCamera != null && gameplayCamera.activeSelf == wantLobbyOn)
            gameplayCamera.SetActive(!wantLobbyOn);
    }
}
