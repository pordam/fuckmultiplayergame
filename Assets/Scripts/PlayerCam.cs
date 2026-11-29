using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using DG.Tweening;
using Unity.Netcode;

public class PlayerCam : MonoBehaviour
{
    public float sensX;
    public float sensY;

    public Transform orientation;
    public Transform camHolder;

    float xRotation;
    float yRotation;

    private void Start()
    {
        // NETCODE: puppets never read local mouse input.
        var netObj = GetComponentInParent<NetworkObject>();
        if (netObj != null && !netObj.IsOwner)
        {
            enabled = false;
            return;
        }

        // NETCODE: lock only when the match starts (lobby keeps cursor free).
        if (GameManager.Instance != null)
        {
            GameManager.OnGameStarted += LockCursor;
            if (GameManager.Instance.CurrentState.Value == GameState.Playing)
                LockCursor();
        }
        else
        {
            LockCursor();
        }
    }

    private void LockCursor()
    {
        Cursor.lockState = CursorLockMode.Locked;
        Cursor.visible = false;
    }

    private void OnDestroy()
    {
        GameManager.OnGameStarted -= LockCursor;
    }

    private void Update()
    {
        if (Cursor.lockState != CursorLockMode.Locked) return;

        // get mouse input (sensitivity multiplier from GameSettings — the
        // Inspector sensX/sensY remain as per-prefab base tuning)
        float mult = GameSettings.Sensitivity;
        float mouseX = Input.GetAxisRaw("Mouse X") * Time.deltaTime * sensX * mult;
        float mouseY = Input.GetAxisRaw("Mouse Y") * Time.deltaTime * sensY * mult;

        yRotation += mouseX;

        xRotation -= mouseY;
        xRotation = Mathf.Clamp(xRotation, -90f, 90f);

        // rotate cam and orientation
        camHolder.rotation = Quaternion.Euler(xRotation, yRotation, 0);
        orientation.rotation = Quaternion.Euler(0, yRotation, 0);
    }

    public void DoFov(float endValue)
    {
        GetComponent<Camera>().DOFieldOfView(endValue, 0.25f);
    }

    /// <summary>Live sensitivity update (GameSettings pushes this).</summary>
    public void ApplySensitivity(float mult)
    {
        // sensX/sensY stay as authored; the multiplier divides cleanly out
        // because Update multiplies by it every frame — nothing to store.
        // Kept as a method so future per-player tuning has a hook.
    }

    public void DoTilt(float zTilt)
    {
        transform.DOLocalRotate(new Vector3(0, 0, zTilt), 0.25f);
    }
}