using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using DG.Tweening;
using Unity.Netcode;

/// <summary>
/// GAME SETTINGS — persistent player preferences + FPS cap.
/// Applied once at boot (TitleScreen loads before any gameplay), saved to
/// PlayerPrefs so settings survive restarts.
///
/// SENSITIVITY MODEL: the game has TWO mouse-look consumers —
///   1. Cinemachine FreeLook rigs (third-person orbit, X speed 150 / Y speed 2)
///   2. PlayerCam (legacy yaw/pitch driver, sensX/sensY fields)
/// Both scale from ONE multiplier (Sensitivity, 0.1–3, default 1). Changing
/// it updates every live FreeLook rig + PlayerCam instance immediately.
/// </summary>
public static class GameSettings
{
    const string KeySens = "sensitivity";
    const string KeyFpsCap = "fpsCap";

    static float _sens = -1f;
    public static float Sensitivity
    {
        get
        {
            if (_sens < 0f) _sens = PlayerPrefs.GetFloat(KeySens, 1f);
            return _sens;
        }
    }

    /// <summary>Set + persist + push to everything alive right now.</summary>
    public static void SetSensitivity(float value)
    {
        _sens = Mathf.Clamp(value, 0.1f, 3f);
        PlayerPrefs.SetFloat(KeySens, _sens);
        PlayerPrefs.Save();

        // Live-update all Cinemachine FreeLook rigs (scene objects).
        foreach (var fl in Object.FindObjectsByType<Cinemachine.CinemachineFreeLook>(
                     FindObjectsSortMode.None))
            ApplyTo(fl, _sens);

        // Live-update PlayerCam instances (on player clones).
        foreach (var pc in Object.FindObjectsByType<PlayerCam>(FindObjectsSortMode.None))
            pc.ApplySensitivity(_sens);
    }

    /// <summary>Scale a FreeLook rig's orbit speeds by the multiplier.
    /// Base speeds (150 X, 2 Y) are the values authored in the scene; we
    /// scale from base, not current, so repeated changes don't compound.</summary>
    public static void ApplyTo(Cinemachine.CinemachineFreeLook fl, float sens)
    {
        if (fl == null) return;
        fl.m_XAxis.m_MaxSpeed = 150f * sens;
        fl.m_YAxis.m_MaxSpeed = 2f * sens;
    }

    /// <summary>Apply saved FPS cap (default 144). VSync must be OFF for the
    /// cap to engage — the project ships with VSync off (low input latency,
    /// the tester's requirement). Don't turn VSync on; it re-introduces lag.</summary>
    public static void ApplyFpsCap()
    {
        int cap = PlayerPrefs.GetInt(KeyFpsCap, 144);
        Application.targetFrameRate = cap;
    }

    public static void SetFpsCap(int cap)
    {
        cap = Mathf.Clamp(cap, 30, 360);
        PlayerPrefs.SetInt(KeyFpsCap, cap);
        PlayerPrefs.Save();
        Application.targetFrameRate = cap;
    }
}
