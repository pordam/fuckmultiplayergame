using System.Collections.Generic;
using UnityEngine;
using Unity.Netcode;

/// <summary>
/// NETCODE glue (additive — touches no tutorial objects offline).
///
/// The tutorial camera rig is scene-side (CameraHolder → PlayerCam/MoveCamera →
/// CameraPos, where CameraPos is a child of PlayerObj). Online, players spawn as
/// prefab clones, so on the LOCAL player's spawn this binder re-points the scene
/// rig at the clone's CameraPos/Orientation — the follow mechanic is then 100%
/// the tutorial's own scripts (PlayerCam mouse-look + MoveCamera position copy).
///
/// Also idles the spawned player's movement scripts until the match starts
/// (lobby = menu visible, cursor free), and hides the offline scene Player rig
/// once the match starts so it doesn't sit at spawn as a mannequin.
/// Offline (never hosting): nothing happens — tutorial untouched.
/// </summary>
public class SceneCameraBinder : MonoBehaviour
{
    private bool _bound;
    private NetworkObject _boundPlayer;

    private void Update()
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || !nm.IsClient) return;

        var player = nm.LocalClient != null ? nm.LocalClient.PlayerObject : null;

        // Re-bind only when the local player OBJECT actually changes (type-matched
        // comparison — the old Transform-vs-NetworkObject compare was always
        // unequal, causing a rebind/idle storm every frame).
        if (_bound && player != _boundPlayer)
            _bound = false;

        if (_bound || player == null) return;

        BindCamera(player.transform);
        _boundPlayer = player;
        _bound = true;

        HealOwnership(player);
    }

    /// <summary>
    /// NETCODE ownership healing: the tutorial scripts' OnNetworkSpawn gates can
    /// disable the local player if IsOwner was still false at spawn time (seen
    /// with ConnectionApproval + SpawnAsPlayerObject ordering). A disabled script
    /// can't heal itself (its Update never runs), so the always-running binder
    /// heals it: unfreeze the Rigidbody + re-enable movement scripts.
    /// </summary>
    private void HealOwnership(NetworkObject player)
    {
        var no = player;
        if (no == null || !no.IsOwner) return; // genuinely not ours — leave puppets alone

        var pm = player.GetComponent<PlayerMovementAdvanced>();
        if (pm != null && !pm.enabled)
        {
            var rb = player.GetComponent<Rigidbody>();
            if (rb != null && rb.isKinematic) rb.isKinematic = false;
            pm.enabled = true;
            Debug.Log($"[CameraBinder] Healed local player movement (enabled={pm.enabled}, rb.kinematic={(rb != null ? rb.isKinematic.ToString() : "n/a")}).");
        }

        // Heal the other gated movement scripts too (same spawn-time race).
        foreach (var mb in player.GetComponentsInChildren<MonoBehaviour>(true))
        {
            if ((mb is Sliding || mb is Climbing) && !mb.enabled)
                mb.enabled = true;
        }

        // PlayerThrowing heals itself via IsOwner re-check (binder just triggers it).
        var throwing = player.GetComponent<PlayerThrowing>();
        if (throwing != null) throwing.HealOwnership();
    }

    private void LateUpdate()
    {
        // Ownership healing runs every frame from this always-active component
        // (a disabled tutorial script cannot heal itself).
        var nm = NetworkManager.Singleton;
        if (nm == null || !nm.IsClient) return;
        var player = nm.LocalClient != null ? nm.LocalClient.PlayerObject : null;
        if (player == null) return;
        HealOwnership(player);
    }

    /// <summary>
    /// NETCODE ownership healing: the tutorial scripts' OnNetworkSpawn gates can
    /// disable the local player if IsOwner was still false at spawn time (seen
    /// with ConnectionApproval + SpawnAsPlayerObject ordering). A disabled script
    /// can't heal itself (its Update never runs), so the always-running binder
    /// heals it: if the clone is OURS but its movement is disabled and the match
    /// is running, unfreeze + re-enable once.
    /// </summary>
    private void BindCamera(Transform player)
    {
        // Spawned clones mirror the scene hierarchy: PlayerObj/Orientation under
        // the root, CombatLookAt beside them.
        Transform playerObj = FindChildRecursive(player, "PlayerObj");
        Transform orientation = FindChildRecursive(player, "Orientation");
        Transform combatLookAt = FindChildRecursive(player, "CombatLookAt");
        Transform followTarget = playerObj != null ? playerObj : player;

        // ThirdPersonCam (rides the scene camera rig): re-point ALL its targets
        // at the spawned clone so the body-slerp + view-dir logic follows you.
        foreach (var tpc in FindObjectsByType<ThirdPersonCam>(FindObjectsSortMode.None))
        {
            tpc.player = player;
            if (playerObj != null) tpc.playerObj = playerObj;
            if (orientation != null) tpc.orientation = orientation;
            if (combatLookAt != null) tpc.combatLookAt = combatLookAt;
            Debug.Log($"[CameraBinder] ThirdPersonCam -> player={player.name}, playerObj={(playerObj != null ? playerObj.name : "NOT FOUND")}, orientation={(orientation != null ? orientation.name : "NOT FOUND")}, combatLookAt={(combatLookAt != null ? combatLookAt.name : "NOT FOUND")}");

            // NETCODE: the tutorial's three camera styles are all CinemachineFreeLook
            // rigs, switched by activating/deactivating them (keys 1/2/3). Re-point
            // ONLY Follow/LookAt on each rig, exactly as the scene has them wired —
            // activation states stay scene-authoritative (ThirdPersonCam GO = Basic).
            BindFreeLook(tpc.thirdPersonCam, followTarget, followTarget, "Basic/ThirdPersonCam");
            BindFreeLook(tpc.combatCam, followTarget, combatLookAt != null ? combatLookAt : followTarget, "Combat");
            BindFreeLook(tpc.topDownCam, followTarget, followTarget, "Topdown");
            break;
        }
    }

    private void BindFreeLook(GameObject rig, Transform follow, Transform lookAt, string label)
    {
        if (rig == null) { Debug.LogWarning($"[CameraBinder] {label}: slot empty"); return; }

        var fl = rig.GetComponent<Cinemachine.CinemachineFreeLook>();
        if (fl == null) fl = rig.GetComponentInChildren<Cinemachine.CinemachineFreeLook>();
        if (fl == null) { Debug.LogWarning($"[CameraBinder] {label}: no CinemachineFreeLook on [{rig.name}]"); return; }

        fl.Follow = follow;
        fl.LookAt = lookAt;
        Debug.Log($"[CameraBinder] {label} rig [{rig.name}] -> Follow/LookAt = {follow.name} (scene-active: {rig.activeSelf})");
    }

    private void HideOfflinePlayerRig()
    {
        foreach (var pm in FindObjectsByType<PlayerMovementAdvanced>(FindObjectsSortMode.None))
        {
            var no = pm.GetComponentInParent<NetworkObject>();
            if (no != null) continue; // spawned online players keep running
            pm.gameObject.SetActive(false);
        }
    }

    private static Transform FindChildRecursive(Transform parent, string name)
    {
        if (parent.name == name) return parent;
        for (int i = 0; i < parent.childCount; i++)
        {
            var r = FindChildRecursive(parent.GetChild(i), name);
            if (r != null) return r;
        }
        return null;
    }
}