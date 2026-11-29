using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Unity.Netcode;
using Cinemachine;

public class ThirdPersonCam : NetworkBehaviour
{
    [Header("References")]
    public Transform orientation;
    public Transform player;
    public Transform playerObj;
    public Rigidbody rb;

    public float rotationSpeed;

    public Transform combatLookAt;

    public GameObject thirdPersonCam;
    public GameObject combatCam;
    public GameObject topDownCam;

    public CameraStyle currentStyle;
    public enum CameraStyle
    {
        Basic,
        Combat,
        Topdown
    }

    private void Start()
    {
        // NETCODE: puppets never drive a camera — disable entirely.
        var netObj = GetComponentInParent<NetworkObject>();
        if (netObj != null && !netObj.IsOwner)
        {
            enabled = false;
            return;
        }

        // NETCODE: in the multiplayer lobby the cursor must stay free until the
        // match starts (GameManager.OnGameStarted). Offline (GameManager absent)
        // locks immediately — single-player behavior unchanged.
        if (GameManager.Instance != null)
        {
            GameManager.OnGameStarted += LockCursor;
            GameManager.OnGameReturned += RestoreLens;
            if (GameManager.Instance.CurrentState.Value == GameState.Playing)
                LockCursor();
            // else: stays unlocked until Start Game
        }
        else
        {
            LockCursor();
        }
    }

    /// <summary>Match ended: force the FreeLook lens back to its base FOV. The
    /// aim-zoom modifies the lens during play; a match ending mid-charge (horn
    /// while RMB held) leaves the lens zoomed — and a rendered-view/projection
    /// mismatch desyncs UITK pointer hit-testing from what's on screen (lobby
    /// buttons appear dead while the view is zoomed). Restore on every return.
    /// </summary>
    private void RestoreLens()
    {
        AimZoom = 0f;
        if (_freeLook != null && _fovCaptured)
        {
            var lens = _freeLook.m_Lens;
            lens.FieldOfView = _baseLensFov;
            _freeLook.m_Lens = lens;
        }
        _fovCaptured = false;   // re-capture the (now restored) baseline next aim
        _baseRestored = true;
    }

    private void LockCursor()
    {
        Cursor.lockState = CursorLockMode.Locked;
        Cursor.visible = false;
    }

    private void OnDestroy()
    {
        GameManager.OnGameStarted -= LockCursor;
        GameManager.OnGameReturned -= RestoreLens;
    }

    private void Update()
    {
        if (Cursor.lockState != CursorLockMode.Locked) return;
        // switch styles (Combat removed — Basic and Topdown only)
        if (Input.GetKeyDown(KeyCode.Alpha1)) SwitchCameraStyle(CameraStyle.Basic);
        if (Input.GetKeyDown(KeyCode.Alpha3)) SwitchCameraStyle(CameraStyle.Topdown);

        // NETCODE: the bound player can be destroyed (disconnect/rejoin/MPPM/
        // team-switch respawn) — a destroyed Transform reads as null; bail out
        // safely this frame.
        if (player == null || orientation == null) return;

        // NETCODE: aim-zoom replaces the old combat-cam switch — while the player
        // charges a throw (holding food + RMB), the Basic camera's FOV tightens
        // and the rig eases toward the shoulder. Charge 0..1 comes from
        // PlayerThrowing. 0 = no zoom.
        if (AimZoom != _lastAimZoom)
        {
            _lastAimZoom = AimZoom;
            ApplyAimZoom(AimZoom);
        }

        // rotate orientation — ESSENTIAL: movement direction derives from
        // orientation.forward/right. This must run even when playerObj is
        // missing (a prefab variant without the model child yet): with the
        // old all-or-nothing guard, a null playerObj froze orientation at its
        // spawn rotation — movement locked to one world direction while the
        // camera orbited = "press W and I spin around".
        Vector3 viewDir = player.position - new Vector3(transform.position.x, player.position.y, transform.position.z);
        orientation.forward = viewDir.normalized;

        // LEGACY MODEL ROTATION REMOVED: ThirdPersonCam used to slerp playerObj
        // toward the input direction here — but PlayerMovementAdvanced.
        // UpdateModelFacing owns the model turn now (with per-prefab
        // modelYawOffset for FBX forward-axis fixes). When both scripts drove
        // the SAME transform (rat prefab: playerObj == the model FBX), this
        // offset-less Slerp ran after and overwrote the offset each frame —
        // yaw offset never visible and rotation jittered ("doesn't follow the
        // yaw / doesn't rotate to movement keys"). One owner: the movement
        // script. The camera only rotates 'orientation' (the movement basis).
    }

    private void ApplyAimZoom(float charge)
    {
        // ZOOM VIA THE FREELOOK'S SHARED LENS: in CM2 the FreeLook has a
        // top-level m_Lens that CommonLens re-applies to all three rigs EVERY
        // frame. Writing per-rig FOV loses that race the moment writes stop
        // (the "zooms then snaps back at full charge" bug) — so we write the
        // TOP-LEVEL lens instead, which CommonLens itself propagates. We also
        // write EVERY frame while charged (cheap) rather than on change only.
        if (_freeLook == null)
        {
            var go = thirdPersonCam != null && thirdPersonCam.activeSelf ? thirdPersonCam
                   : topDownCam != null && topDownCam.activeSelf ? topDownCam
                   : null;
            if (go == null) return;
            _freeLook = go.GetComponent<Cinemachine.CinemachineFreeLook>();
            if (_freeLook == null) return;
            _fovCaptured = false;
        }

        if (!_fovCaptured)
        {
            _baseLensFov = _freeLook.m_Lens.FieldOfView;
            _fovCaptured = true;
        }

        if (charge > 0f)
        {
            var lens = _freeLook.m_Lens;
            lens.FieldOfView = _baseLensFov * (1f - aimZoomTighten * charge);
            _freeLook.m_Lens = lens;
        }
        else if (_fovCaptured && !_baseRestored)
        {
            var lens = _freeLook.m_Lens;
            lens.FieldOfView = _baseLensFov;
            _freeLook.m_Lens = lens;
            _baseRestored = true;
        }

        if (charge > 0f) _baseRestored = false;
    }

    private void SwitchCameraStyle(CameraStyle newStyle)
    {
        // Null-safe rig switching: the CombatCam GameObject was removed from the
        // scene (the aim-switch system it served is gone) — SetActive on a
        // destroyed reference threw UnassignedReferenceException every style
        // change, aborting Update mid-frame.
        if (combatCam != null) combatCam.SetActive(false);
        if (thirdPersonCam != null) thirdPersonCam.SetActive(false);
        if (topDownCam != null) topDownCam.SetActive(false);

        if (newStyle == CameraStyle.Basic && thirdPersonCam != null) thirdPersonCam.SetActive(true);
        if (newStyle == CameraStyle.Combat && combatCam != null) combatCam.SetActive(true); // legacy: never switched to
        if (newStyle == CameraStyle.Topdown && topDownCam != null) topDownCam.SetActive(true);

        currentStyle = newStyle;
        _freeLook = null;      // re-resolve the new rig
        _fovCaptured = false;  // re-capture its baseline FOV
        // NETCODE: remember the player's manual choice so aim-zoom can restore
        // the correct baseline (manual keys 1/3 always win).
    }

    // NETCODE: aim-zoom state (set by PlayerThrowing on the local player).
    public bool AimOverride { get; set; } // legacy — no longer used by PlayerThrowing

    /// <summary>Charge 0..1 from PlayerThrowing — drives the FOV zoom while aiming.</summary>
    public float AimZoom { get; set; }
    public void SetAimZoom(float charge) => AimZoom = charge;
    private float _lastAimZoom = -1f;
    private Cinemachine.CinemachineFreeLook _freeLook;
    private float _baseLensFov;
    private bool _fovCaptured;
    private bool _baseRestored;
    private CameraStyle _preferredStyle = CameraStyle.Basic;

    [Header("Aim zoom")]
    [Tooltip("How much the FOV tightens at full charge (0.3 = 30% tighter FOV).")]
    public float aimZoomTighten = 0.3f;
}
