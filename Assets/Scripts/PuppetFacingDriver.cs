using Unity.Netcode;
using UnityEngine;

/// <summary>
/// PUPPET FACING DRIVER — runs on the MODEL child of non-owner players.
/// PlayerMovementAdvanced disables itself for puppets (no input), which also
/// killed its Update → the replicated FacingYaw was never applied and remote
/// players appeared frozen at spawn rotation ("P1 faces sideways all the
/// time" for P2). This tiny component is added by OnNetworkSpawn on the model
/// and only does one thing: ease the model's yaw toward the owner's
/// replicated FacingYaw. No input, no physics, no relay — read-only follower.
/// </summary>
public class PuppetFacingDriver : MonoBehaviour
{
    [HideInInspector] public PlayerMovementAdvanced source;

    private void LateUpdate()
    {
        if (source == null || transform.parent == null) return;

        float target = source.FacingYaw.Value;
        float current = transform.eulerAngles.y;
        float next = Mathf.MoveTowardsAngle(current, target, source.modelTurnSpeed * Time.deltaTime);
        transform.rotation = Quaternion.Euler(transform.eulerAngles.x, next, transform.eulerAngles.z);
    }
}
