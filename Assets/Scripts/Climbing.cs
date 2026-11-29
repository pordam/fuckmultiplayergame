using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Unity.Netcode;

public class Climbing : MonoBehaviour
{
    [Header("References")]
    public Transform orientation;
    public Rigidbody rb;
    public PlayerMovementAdvanced pm;
    public LayerMask whatIsWall;

    [Header("Climbing")]
    [Tooltip("HOLD while facing a wall (airborne) = climb.")]
    public KeyCode climbKey = KeyCode.Space;
    public float climbSpeed;
    public float maxClimbTime;
    private float climbTimer;

    private bool climbing;

    [Header("ClimbJumping")]
    public float climbJumpUpForce;
    public float climbJumpBackForce;

    public KeyCode jumpKey = KeyCode.Space;
    public int climbJumps;
    private int climbJumpsLeft;

    [Header("Detection")]
    public float detectionLength;
    public float sphereCastRadius;
    public float maxWallLookAngle;
    private float wallLookAngle;

    private RaycastHit frontWallHit;
    private bool wallFront;

    private Transform lastWall;
    private Vector3 lastWallNormal;
    public float minWallNormalAngleChange;

    [Header("Exiting")]
    public bool exitingWall;
    public float exitWallTime;
    private float exitWallTimer;


    private void Start()
    {
        // NETCODE: prefab can't carry scene references — auto-resolve.
        if (orientation == null)
            orientation = transform.Find("Orientation");

        // NETCODE: puppets never run local input.
        var netObj = GetComponentInParent<NetworkObject>();
        if (netObj != null && !netObj.IsOwner) { enabled = false; return; }
    }

    private void Update()
    {
        // NETCODE-tutorial mod: wallrunning was REMOVED from the game, and its
        // interaction gates with this script went with it. Climbing is standalone:
        // hold Space while facing a wall (airborne) to climb; ground gate below.
        WallCheck();
        StateMachine();

        if (climbing && !exitingWall) ClimbingMovement();

        // NETCODE-tutorial mod: hard ground gate — climbing requires being
        // AIRBORNE. Walking on the floor must never climb, and touching down
        // mid-climb stops it.
        if (IsGrounded && (climbing || exitingWall))
        {
            if (climbing) StopClimbing();
            exitingWall = false;
            exitWallTimer = 0f;
        }
    }

    // NETCODE-tutorial mod: cached grounded reference (pm.grounded is the
    // movement script's own, reliable ground ray).
    private bool IsGrounded => pm != null && pm.grounded;

    private void StateMachine()
    {
        // State - Climbing
        // NETCODE-tutorial mod (input model): climb requires HOLDING Space while
        // facing a wall (airborne). Holding Ctrl = wallrun system's job instead —
        // key-gating makes the two systems mutually exclusive by input.
        if (wallFront && !IsGrounded && Input.GetKey(climbKey) && Input.GetKey(KeyCode.W) && wallLookAngle < maxWallLookAngle && !exitingWall)
        {
            // NETCODE-tutorial fix: don't phantom-climb the floor — a climbing
            // surface must be steep (normal far from up). This kills the
            // "rocket ascent" when the cast grazes the ground mid-jump.
            bool steepEnough = Vector3.Angle(frontWallHit.normal, Vector3.up) > 60f;
            if (steepEnough)
            {
                if (!climbing && climbTimer > 0) StartClimbing();

                // timer
                if (climbTimer > 0) climbTimer -= Time.deltaTime;
                if (climbTimer < 0) StopClimbing();
            }
            else if (climbing)
            {
                StopClimbing();
            }
        }

        // State 2 - Exiting
        else if (exitingWall)
        {
            if (climbing) StopClimbing();

            if (exitWallTimer > 0) exitWallTimer -= Time.deltaTime;
            if (exitWallTimer < 0) exitingWall = false;
        }

        // State 3 - None
        else
        {
            if (climbing) StopClimbing();
        }

        if (wallFront && Input.GetKeyDown(jumpKey) && climbJumpsLeft > 0) ClimbJump();
    }

    private void WallCheck()
    {
        // NETCODE-tutorial fix (brick/lattice walls): the raw spherecast misses
        // through gaps between bricks, which flipped states every frame and let
        // the "grounded/newWall" refresh below refill the climb budget forever
        // (infinite climbing). Sticky memory: once on a wall, brief detection
        // dropouts (up to wallStickyTime) still count as wallFront.
        bool rawHit = Physics.SphereCast(transform.position, sphereCastRadius, orientation.forward, out frontWallHit, detectionLength, whatIsWall);

        if (rawHit)
        {
            wallFront = true;
            _stickyWallTimer = wallStickyTime;
        }
        else if (_stickyWallTimer > 0f && lastWall != null)
        {
            _stickyWallTimer -= Time.deltaTime;
            wallFront = true; // pretend still on the wall through the gap
        }
        else
        {
            wallFront = false;
        }

        if (!wallFront) return;

        wallLookAngle = Vector3.Angle(orientation.forward, -frontWallHit.normal);

        bool newWall = frontWallHit.transform != lastWall || Mathf.Abs(Vector3.Angle(lastWallNormal, frontWallHit.normal)) > minWallNormalAngleChange;

        // NETCODE-tutorial mod: budget refresh only on GENUINE ground contact or a
        // genuinely NEW wall — NOT on grounded (grounded can't happen while
        // climbing, and refreshing on it was the infinite-brick-climb enabler
        // combined with state flapping). Grounded now STOPS climbing (Update gate).
        if (wallFront && newWall)
        {
            climbTimer = maxClimbTime;
            climbJumpsLeft = climbJumps;
        }
    }

    [Header("Brick-wall tolerance")]
    [Tooltip("How long a detection dropout (gap between bricks) still counts as 'on the wall'.")]
    public float wallStickyTime = 0.25f;
    private float _stickyWallTimer;

    private void StartClimbing()
    {
        climbing = true;
        pm.climbing = true;

        lastWall = frontWallHit.transform;
        lastWallNormal = frontWallHit.normal;

        /// idea - camera fov change
    }

    private void ClimbingMovement()
    {
        rb.linearVelocity = new Vector3(rb.linearVelocity.x, climbSpeed, rb.linearVelocity.z);

        /// idea - sound effect
    }

    private void StopClimbing()
    {
        climbing = false;
        pm.climbing = false;

        /// idea - particle effect
        /// idea - sound effect
    }

    private void ClimbJump()
    {
        if (pm.grounded) return;

        print("climbjump");

        exitingWall = true;
        exitWallTimer = exitWallTime;

        Vector3 forceToApply = transform.up * climbJumpUpForce + frontWallHit.normal * climbJumpBackForce;

        rb.linearVelocity = new Vector3(rb.linearVelocity.x, 0f, rb.linearVelocity.z);
        rb.AddForce(forceToApply, ForceMode.Impulse);

        climbJumpsLeft--;
    }
}
