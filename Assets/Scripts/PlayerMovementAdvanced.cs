using System.Collections;
using TMPro;
using Unity.Netcode;
using UnityEngine;

public class PlayerMovementAdvanced : NetworkBehaviour
{
	public enum MovementState
	{
		freeze,
		unlimited,
		walking,
		sprinting,
		wallrunning,
		climbing,
		vaulting,
		crouching,
		sliding,
		air
	}

	[Header("Movement")]
	private float moveSpeed;

	private float desiredMoveSpeed;

	private float lastDesiredMoveSpeed;

	public float walkSpeed;

	public float sprintSpeed;

	public float slideSpeed;

	public float wallrunSpeed;

	public float climbSpeed;

	public float vaultSpeed;

	public float airMinSpeed;

	public float speedIncreaseMultiplier;

	public float slopeIncreaseMultiplier;

	public float groundDrag;

	[Header("Jumping")]
	public float jumpForce;

	public float jumpCooldown;

	public float airMultiplier;

	private bool readyToJump;

	[Header("Crouching")]
	public float crouchSpeed;

	public float crouchYScale;

	private float startYScale;

	[Header("Keybinds")]
	public KeyCode jumpKey = (KeyCode)32;

	public KeyCode sprintKey = (KeyCode)304;

	public KeyCode crouchKey = (KeyCode)306;

	[Header("Ground Check")]
	public float playerHeight;

	public LayerMask whatIsGround;

	public bool grounded;

	[Header("Step Assist")]
	[Tooltip("Max ledge height the player auto-climbs (meters). Chair legs, small bumps, floor seams. 0 = disabled.")]
	public float stepHeight = 0.025f;

	[Tooltip("Extra distance above stepHeight the probe casts from (must exceed stepHeight).")]
	public float stepProbeMargin = 0.03f;

	[HideInInspector]
	public float LastFallImpactSpeed;

	[Header("Sliding")]
	[Tooltip("Damping while sliding â€” bleeds momentum until the slide ends. Higher = shorter slides.")]
	public float slideDamping = 1.5f;

	[Header("Slope Handling")]
	public float maxSlopeAngle = 50f;

	private RaycastHit slopeHit;

	private bool exitingSlope;

	[Header("References")]
	public Climbing climbingScript;

	public Transform orientation;

	[HideInInspector]
	public float SpeedMultiplier = 1f;

	[Header("Gravity")]
	[Tooltip("Extra downward force while falling (player feel only). 0 = tutorial default.")]
	public float fallExtraGravity = 15f;

	private float horizontalInput;

	private float verticalInput;

	private Vector3 moveDirection;

	private Rigidbody rb;

	public MovementState state;

	public bool sliding;

	public bool crouching;

	public bool wallrunning;

	public bool climbing;

	public bool vaulting;

	public bool freeze;

	public bool unlimited;

	public bool restricted;

	public TextMeshProUGUI text_speed;

	public TextMeshProUGUI text_mode;

	private bool keepMomentum;

	[Header("Model Facing")]
	[Tooltip("The visual model child (ModelHolder) that turns to face the movement direction. The root must stay unrotated (Rigidbody + capsule live there). Empty = auto-find a child named ModelHolder/Model.")]
	[SerializeField]
	private Transform modelTransform;

	[Tooltip("How fast the model turns toward the movement direction (degrees per second).")]
	[SerializeField]
	public float modelTurnSpeed = 720f;

	[Tooltip("Extra yaw applied to the facing target â€” set 180 if the model walks backwards (FBX forward-axis mismatch).")]
	[SerializeField]
	private float modelYawOffset;

	[Header("Void Safety Net")]
	[Tooltip("Y below which the player is considered lost to the void and teleported back. -999 = auto (lowest collider in scene minus 2m). Client-authoritative: runs on the OWNER so the fix sticks against the ClientNetworkTransform's position broadcasts (a server-side teleport gets overwritten by the owner's next commit).")]
	[SerializeField]
	private float voidKillY = -999f;

	[Tooltip("Seconds to keep watching after a void rescue â€” if the rescued position ALSO falls through, escalate to a fresh raycast-safe teleport above the ground below.")]
	[SerializeField]
	private float voidRescueGrace = 2f;

	private float _killY = -1000f;

	private Vector3 _lastSafePos;

	private float _lastSafeTime;

	private float _rescueCooldownUntil;

	private int _voidRescues;

	private string _lastSpeedText;

	private string _lastModeText;

	private void Start()
	{
		//IL_01c1: Unknown result type (might be due to invalid IL or missing references)
		//IL_00b7: Unknown result type (might be due to invalid IL or missing references)
		//IL_00bd: Expected O, but got Unknown
		if ((Object)(object)orientation == (Object)null)
		{
			orientation = ((Component)this).transform.Find("Orientation");
		}
		if ((Object)(object)orientation == (Object)null)
		{
			Debug.LogError((object)"PlayerMovementAdvanced: no 'Orientation' child found â€” add one to the player prefab (movement direction depends on it).", (Object)(object)this);
		}
		if ((Object)(object)modelTransform == (Object)null)
		{
			modelTransform = ((Component)this).transform.Find("ModelHolder");
			if ((Object)(object)modelTransform == (Object)null)
			{
				Transform val = ((Component)this).transform.Find("Model");
				if ((Object)(object)val == (Object)null && ((Component)this).transform.childCount > 0)
				{
					foreach (Transform item in ((Component)this).transform)
					{
						Transform val2 = item;
						if (!(((Object)val2).name == "Orientation") && !(((Object)val2).name == "PlayerCam") && !((Object)val2).name.EndsWith("Cam") && !((Object)(object)((Component)val2).GetComponent<Rigidbody>() != (Object)null) && !((Object)(object)((Component)val2).GetComponent<Collider>() != (Object)null))
						{
							modelTransform = val2;
							break;
						}
					}
				}
				else
				{
					modelTransform = val;
				}
			}
			if ((Object)(object)modelTransform != (Object)null)
			{
			}
		}
		if ((Object)(object)climbingScript == (Object)null)
		{
			climbingScript = ((Component)this).GetComponent<Climbing>();
		}
		if ((Object)(object)climbingScript == (Object)null)
		{
			Debug.LogError((object)"PlayerMovementAdvanced: no Climbing component found â€” add one to the player prefab (MovePlayer depends on it).", (Object)(object)this);
		}
		rb = ((Component)this).GetComponent<Rigidbody>();
		rb.freezeRotation = true;
		readyToJump = true;
		startYScale = ((Component)this).transform.localScale.y;
	}

	public override void OnNetworkSpawn()
	{
		if (!base.IsOwner)
		{
			Rigidbody component = ((Component)this).GetComponent<Rigidbody>();
			if ((Object)(object)component != (Object)null)
			{
				component.isKinematic = true;
			}
			((Behaviour)this).enabled = false;

			// PUPPET FACING: this component is disabled for puppets (input off),
			// but the model must still turn to the replicated FacingYaw. Run the
			// puppet-side facing on a separate always-enabled helper component
			// so rotation sync survives the disable.
			if (modelTransform == null)
				modelTransform = transform.Find("ModelHolder");
			if (modelTransform == null)
			{
				Transform t = transform.Find("Model");
				if (t != null) modelTransform = t;
			}
			if (modelTransform != null)
			{
				var driver = modelTransform.gameObject.AddComponent<PuppetFacingDriver>();
				driver.source = this;
			}
		}
		else if ((Object)(object)rb != (Object)null)
		{
			rb.isKinematic = false;
		}
	}

	private void LateUpdate()
	{
	}

	private void Update()
	{
		//IL_0091: Unknown result type (might be due to invalid IL or missing references)
		//IL_009b: Unknown result type (might be due to invalid IL or missing references)
		//IL_00c2: Unknown result type (might be due to invalid IL or missing references)
		//IL_0044: Unknown result type (might be due to invalid IL or missing references)
		//IL_004e: Unknown result type (might be due to invalid IL or missing references)
		//IL_0075: Unknown result type (might be due to invalid IL or missing references)
		//IL_0108: Unknown result type (might be due to invalid IL or missing references)
		//IL_0120: Unknown result type (might be due to invalid IL or missing references)
		//IL_0146: Unknown result type (might be due to invalid IL or missing references)
		//IL_015d: Unknown result type (might be due to invalid IL or missing references)
		//IL_0168: Unknown result type (might be due to invalid IL or missing references)
		RaycastHit val = default(RaycastHit);
		if ((Object)(object)GameManager.Instance != (Object)null && GameManager.Instance.CurrentState.Value != GameState.Playing)
		{
			horizontalInput = 0f;
			verticalInput = 0f;
			grounded = Physics.SphereCast(((Component)this).transform.position, 0.02f, Vector3.down, out _, playerHeight * 0.5f + playerHeight * 1f - 0.02f, whatIsGround);
			return;
		}
		grounded = Physics.SphereCast(((Component)this).transform.position, 0.02f, Vector3.down, out _, playerHeight * 0.5f + playerHeight * 1f - 0.02f, whatIsGround);
		MyInput();
		SpeedControl();
		StateHandler();
		TextStuff();
		UpdateModelFacing();
		VoidSafetyNet();
		UpdateFootsteps();
		if (!grounded && rb.linearVelocity.y < 0f)
		{
			LastFallImpactSpeed = 0f - rb.linearVelocity.y;
		}
		if (!grounded && !wallrunning && rb.linearVelocity.y < 0f)
		{
			rb.AddForce(Vector3.down * fallExtraGravity, (ForceMode)0);
		}
		if (sliding)
		{
			rb.linearDamping = slideDamping;
		}
		else if (state == MovementState.walking || state == MovementState.sprinting || state == MovementState.crouching)
		{
			rb.linearDamping = groundDrag;
		}
		else
		{
			rb.linearDamping = 0f;
		}
	}

	private void FixedUpdate()
	{
		//IL_0048: Unknown result type (might be due to invalid IL or missing references)
		//IL_0053: Unknown result type (might be due to invalid IL or missing references)
		//IL_005e: Unknown result type (might be due to invalid IL or missing references)
		//IL_0069: Unknown result type (might be due to invalid IL or missing references)
		//IL_006e: Unknown result type (might be due to invalid IL or missing references)
		//IL_0073: Unknown result type (might be due to invalid IL or missing references)
		//IL_009e: Unknown result type (might be due to invalid IL or missing references)
		//IL_00b8: Unknown result type (might be due to invalid IL or missing references)
		//IL_00bd: Unknown result type (might be due to invalid IL or missing references)
		//IL_00cf: Unknown result type (might be due to invalid IL or missing references)
		//IL_00d4: Unknown result type (might be due to invalid IL or missing references)
		//IL_00d9: Unknown result type (might be due to invalid IL or missing references)
		//IL_00e0: Unknown result type (might be due to invalid IL or missing references)
		//IL_00e6: Unknown result type (might be due to invalid IL or missing references)
		//IL_00eb: Unknown result type (might be due to invalid IL or missing references)
		//IL_0100: Unknown result type (might be due to invalid IL or missing references)
		//IL_0101: Unknown result type (might be due to invalid IL or missing references)
		//IL_010f: Unknown result type (might be due to invalid IL or missing references)
		//IL_0114: Unknown result type (might be due to invalid IL or missing references)
		//IL_011e: Unknown result type (might be due to invalid IL or missing references)
		//IL_0133: Unknown result type (might be due to invalid IL or missing references)
		//IL_014a: Unknown result type (might be due to invalid IL or missing references)
		//IL_015a: Unknown result type (might be due to invalid IL or missing references)
		//IL_017e: Unknown result type (might be due to invalid IL or missing references)
		//IL_018e: Unknown result type (might be due to invalid IL or missing references)
		//IL_01b3: Unknown result type (might be due to invalid IL or missing references)
		//IL_01b8: Unknown result type (might be due to invalid IL or missing references)
		//IL_01cf: Unknown result type (might be due to invalid IL or missing references)
		//IL_01d4: Unknown result type (might be due to invalid IL or missing references)
		//IL_01d9: Unknown result type (might be due to invalid IL or missing references)
		//IL_01e7: Unknown result type (might be due to invalid IL or missing references)
		//IL_01ec: Unknown result type (might be due to invalid IL or missing references)
		//IL_01f3: Unknown result type (might be due to invalid IL or missing references)
		//IL_0203: Unknown result type (might be due to invalid IL or missing references)
		//IL_0208: Unknown result type (might be due to invalid IL or missing references)
		//IL_0210: Unknown result type (might be due to invalid IL or missing references)
		//IL_0217: Unknown result type (might be due to invalid IL or missing references)
		//IL_0228: Unknown result type (might be due to invalid IL or missing references)
		//IL_022f: Unknown result type (might be due to invalid IL or missing references)
		MovePlayer();
		if (stepHeight > 0f && grounded && !sliding && !climbing && !wallrunning)
		{
			Vector3 val = orientation.forward * verticalInput + orientation.right * horizontalInput;
			val.y = 0f;
			val.Normalize();
			if (val.sqrMagnitude > 0.01f && rb.linearVelocity.y <= 0.5f)
			{
				Vector3 val2 = ((Component)this).transform.position + Vector3.up * (stepHeight + stepProbeMargin);
				float num = 0.12f;
				RaycastHit val3 = default(RaycastHit);
				RaycastHit val4 = default(RaycastHit);
				if (Physics.SphereCast(val2, 0.02f, val, out val3, num, whatIsGround, (QueryTriggerInteraction)1) && Physics.SphereCast(val2 + val * (val3.distance + 0.04f), 0.02f, Vector3.down, out val4, stepHeight + stepProbeMargin, whatIsGround, (QueryTriggerInteraction)1) && val4.point.y > ((Component)this).transform.position.y - playerHeight * 0.5f + 0.005f && val4.point.y <= ((Component)this).transform.position.y - playerHeight * 0.5f + stepHeight)
				{
					Vector3 val5 = val4.point + Vector3.up * (playerHeight * 0.5f + 0.005f);
					rb.position = Vector3.Lerp(rb.position, val5, 0.6f);
					Vector3 linearVelocity = rb.linearVelocity;
					rb.linearVelocity = new Vector3(linearVelocity.x, Mathf.Max(linearVelocity.y, 0.5f), linearVelocity.z);
				}
			}
		}
		if (!wallrunning)
		{
			rb.useGravity = !OnSlope();
		}
	}

	private void MyInput()
	{
		//IL_0021: Unknown result type (might be due to invalid IL or missing references)
		//IL_005c: Unknown result type (might be due to invalid IL or missing references)
		//IL_00db: Unknown result type (might be due to invalid IL or missing references)
		//IL_00f3: Unknown result type (might be due to invalid IL or missing references)
		//IL_0109: Unknown result type (might be due to invalid IL or missing references)
		//IL_0113: Unknown result type (might be due to invalid IL or missing references)
		//IL_008e: Unknown result type (might be due to invalid IL or missing references)
		//IL_00a4: Unknown result type (might be due to invalid IL or missing references)
		//IL_00ae: Unknown result type (might be due to invalid IL or missing references)
		//IL_00be: Unknown result type (might be due to invalid IL or missing references)
		//IL_00c8: Unknown result type (might be due to invalid IL or missing references)
		horizontalInput = Input.GetAxisRaw("Horizontal");
		verticalInput = Input.GetAxisRaw("Vertical");
		if (Input.GetKey(jumpKey) && readyToJump && grounded)
		{
			readyToJump = false;
			Jump();
			((MonoBehaviour)this).Invoke("ResetJump", jumpCooldown);
		}
		if (Input.GetKeyDown(crouchKey) && horizontalInput == 0f && verticalInput == 0f)
		{
			((Component)this).transform.localScale = new Vector3(((Component)this).transform.localScale.x, crouchYScale, ((Component)this).transform.localScale.z);
			rb.AddForce(Vector3.down * 5f, (ForceMode)1);
			crouching = true;
		}
		if (Input.GetKeyUp(crouchKey))
		{
			((Component)this).transform.localScale = new Vector3(((Component)this).transform.localScale.x, startYScale, ((Component)this).transform.localScale.z);
			crouching = false;
		}
	}

	private void StateHandler()
	{
		//IL_0015: Unknown result type (might be due to invalid IL or missing references)
		//IL_00cb: Unknown result type (might be due to invalid IL or missing references)
		//IL_012b: Unknown result type (might be due to invalid IL or missing references)
		if (freeze)
		{
			state = MovementState.freeze;
			rb.linearVelocity = Vector3.zero;
			desiredMoveSpeed = 0f;
		}
		else if (unlimited)
		{
			state = MovementState.unlimited;
			desiredMoveSpeed = 999f;
		}
		else if (vaulting)
		{
			state = MovementState.vaulting;
			desiredMoveSpeed = vaultSpeed;
		}
		else if (climbing)
		{
			state = MovementState.climbing;
			desiredMoveSpeed = climbSpeed;
		}
		else if (wallrunning)
		{
			state = MovementState.wallrunning;
			desiredMoveSpeed = wallrunSpeed;
		}
		else if (sliding)
		{
			state = MovementState.sliding;
			if (OnSlope() && rb.linearVelocity.y < 0.1f)
			{
				desiredMoveSpeed = sprintSpeed;
				keepMomentum = true;
			}
			else
			{
				desiredMoveSpeed = sprintSpeed;
			}
		}
		else if (crouching)
		{
			state = MovementState.crouching;
			desiredMoveSpeed = crouchSpeed;
		}
		else if (grounded && Input.GetKey(sprintKey))
		{
			state = MovementState.sprinting;
			desiredMoveSpeed = sprintSpeed;
		}
		else if (grounded)
		{
			state = MovementState.walking;
			desiredMoveSpeed = walkSpeed;
		}
		else
		{
			state = MovementState.air;
			if (moveSpeed < airMinSpeed)
			{
				desiredMoveSpeed = airMinSpeed;
			}
		}
		if (desiredMoveSpeed != lastDesiredMoveSpeed)
		{
			if (keepMomentum)
			{
				((MonoBehaviour)this).StopAllCoroutines();
				((MonoBehaviour)this).StartCoroutine(SmoothlyLerpMoveSpeed());
			}
			else
			{
				moveSpeed = desiredMoveSpeed * SpeedMultiplier;
			}
		}
		lastDesiredMoveSpeed = desiredMoveSpeed;
		if (Mathf.Abs(desiredMoveSpeed - moveSpeed) < 0.1f)
		{
			keepMomentum = false;
		}
	}

	private IEnumerator SmoothlyLerpMoveSpeed()
	{
		float time = 0f;
		float difference = Mathf.Abs(desiredMoveSpeed - moveSpeed);
		float startValue = moveSpeed;
		while (time < difference)
		{
			moveSpeed = Mathf.Lerp(startValue, desiredMoveSpeed * SpeedMultiplier, time / difference);
			if (OnSlope())
			{
				float num = Vector3.Angle(Vector3.up, slopeHit.normal);
				float num2 = 1f + num / 90f;
				time += Time.deltaTime * speedIncreaseMultiplier * slopeIncreaseMultiplier * num2;
			}
			else
			{
				time += Time.deltaTime * speedIncreaseMultiplier;
			}
			yield return null;
		}
		moveSpeed = desiredMoveSpeed;
	}

		// NETWORKED FACING: the model child's yaw, written by the owner, read by
	// puppets. The root never rotates (Rigidbody + camera rig depend on it),
	// and ClientNetworkTransform only syncs the root — without this variable
	// puppets see every other player frozen at spawn rotation ("P1 faces
	// sideways all the time").
	public readonly NetworkVariable<float> FacingYaw = new NetworkVariable<float>(
		0f, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);

	private float _lastSentYaw;
private void UpdateModelFacing()
	{
		//IL_0030: Unknown result type (might be due to invalid IL or missing references)
		//IL_003b: Unknown result type (might be due to invalid IL or missing references)
		//IL_0046: Unknown result type (might be due to invalid IL or missing references)
		//IL_0051: Unknown result type (might be due to invalid IL or missing references)
		//IL_0056: Unknown result type (might be due to invalid IL or missing references)
		//IL_005b: Unknown result type (might be due to invalid IL or missing references)
		//IL_0077: Unknown result type (might be due to invalid IL or missing references)
		//IL_0078: Unknown result type (might be due to invalid IL or missing references)
		//IL_007d: Unknown result type (might be due to invalid IL or missing references)
		//IL_0092: Unknown result type (might be due to invalid IL or missing references)
		//IL_0097: Unknown result type (might be due to invalid IL or missing references)
		//IL_009c: Unknown result type (might be due to invalid IL or missing references)
		//IL_00a9: Unknown result type (might be due to invalid IL or missing references)
		//IL_00ae: Unknown result type (might be due to invalid IL or missing references)
		//IL_00bb: Unknown result type (might be due to invalid IL or missing references)
		if ((Object)(object)modelTransform == (Object)null) return;

		if (IsOwner)
		{
			// Owner: local rotation (keep last facing when idle) + publish yaw.
			if (horizontalInput != 0f || verticalInput != 0f)
			{
				Vector3 val = orientation.forward * verticalInput + orientation.right * horizontalInput;
				val.y = 0f;
				if (!(val.sqrMagnitude < 0.0001f))
				{
					Quaternion val2 = Quaternion.LookRotation(val, Vector3.up) * Quaternion.Euler(0f, modelYawOffset, 0f);
					modelTransform.rotation = Quaternion.RotateTowards(modelTransform.rotation, val2, modelTurnSpeed * Time.deltaTime);
				}
			}

			// Publish yaw only when it meaningfully changed (delta compression).
			float yaw = modelTransform.eulerAngles.y;
			if (Mathf.Abs(Mathf.DeltaAngle(yaw, _lastSentYaw)) > 2f)
			{
				FacingYaw.Value = yaw;
				_lastSentYaw = yaw;
			}
		}
		else
		{
			// Puppet: ease the model toward the owner's replicated yaw.
			float current = modelTransform.eulerAngles.y;
			float next = Mathf.MoveTowardsAngle(current, FacingYaw.Value, modelTurnSpeed * Time.deltaTime);
			modelTransform.rotation = Quaternion.Euler(modelTransform.eulerAngles.x, next, modelTransform.eulerAngles.z);
		}
	}

	private void VoidSafetyNet()
	{
		//IL_00a5: Unknown result type (might be due to invalid IL or missing references)
		//IL_00c5: Unknown result type (might be due to invalid IL or missing references)
		//IL_0197: Unknown result type (might be due to invalid IL or missing references)
		//IL_01ac: Unknown result type (might be due to invalid IL or missing references)
		//IL_01b6: Unknown result type (might be due to invalid IL or missing references)
		//IL_01bb: Unknown result type (might be due to invalid IL or missing references)
		//IL_01c8: Unknown result type (might be due to invalid IL or missing references)
		//IL_00dd: Unknown result type (might be due to invalid IL or missing references)
		//IL_00e2: Unknown result type (might be due to invalid IL or missing references)
		//IL_004a: Unknown result type (might be due to invalid IL or missing references)
		//IL_0205: Unknown result type (might be due to invalid IL or missing references)
		//IL_020a: Unknown result type (might be due to invalid IL or missing references)
		//IL_0214: Unknown result type (might be due to invalid IL or missing references)
		//IL_0219: Unknown result type (might be due to invalid IL or missing references)
		//IL_021e: Unknown result type (might be due to invalid IL or missing references)
		//IL_01dc: Unknown result type (might be due to invalid IL or missing references)
		//IL_01e1: Unknown result type (might be due to invalid IL or missing references)
		//IL_01f2: Unknown result type (might be due to invalid IL or missing references)
		//IL_01f7: Unknown result type (might be due to invalid IL or missing references)
		//IL_01fc: Unknown result type (might be due to invalid IL or missing references)
		//IL_005a: Unknown result type (might be due to invalid IL or missing references)
		//IL_005f: Unknown result type (might be due to invalid IL or missing references)
		//IL_0063: Unknown result type (might be due to invalid IL or missing references)
		//IL_022a: Unknown result type (might be due to invalid IL or missing references)
		//IL_014b: Unknown result type (might be due to invalid IL or missing references)
		//IL_0150: Unknown result type (might be due to invalid IL or missing references)
		//IL_0161: Unknown result type (might be due to invalid IL or missing references)
		//IL_0166: Unknown result type (might be due to invalid IL or missing references)
		//IL_016b: Unknown result type (might be due to invalid IL or missing references)
		//IL_0178: Unknown result type (might be due to invalid IL or missing references)
		//IL_0240: Unknown result type (might be due to invalid IL or missing references)
		//IL_024c: Unknown result type (might be due to invalid IL or missing references)
		//IL_025c: Unknown result type (might be due to invalid IL or missing references)
		if (!base.IsOwner)
		{
			return;
		}
		if (_killY < -900f)
		{
			float num = 0f;
			Collider[] array = Object.FindObjectsByType<Collider>((FindObjectsSortMode)0);
			foreach (Collider val in array)
			{
				if (!val.isTrigger && ((1 << ((Component)val).gameObject.layer) & whatIsGround) != 0)
				{
					float num2 = num;
					Bounds bounds = val.bounds;
					num = Mathf.Min(num2, bounds.min.y);
				}
			}
			_killY = ((voidKillY > -900f) ? voidKillY : (num - 2f));
		}
		if (((Component)this).transform.position.y > _killY)
		{
			if (grounded && rb.linearVelocity.y <= 0.1f)
			{
				_lastSafePos = ((Component)this).transform.position;
				_lastSafeTime = Time.time;
			}
		}
		else if (!(Time.time < _rescueCooldownUntil))
		{
			_rescueCooldownUntil = Time.time + voidRescueGrace;
			_voidRescues++;
			Vector3 val2;
			if (_voidRescues == 1 && _lastSafeTime > 0f && Time.time - _lastSafeTime < 10f)
			{
				val2 = _lastSafePos + Vector3.up * (playerHeight * 0.6f);
				Debug.LogWarning((object)$"[VoidNet] {((Object)this).name} fell through the floor â€” returning to last safe ground ({_lastSafePos}).");
			}
			else
			{
				RaycastHit val3 = default(RaycastHit);
				val2 = ((!Physics.Raycast(new Vector3(((Component)this).transform.position.x, 50f, ((Component)this).transform.position.z), Vector3.down, out val3, 200f, whatIsGround, (QueryTriggerInteraction)1)) ? (((Component)this).transform.position + Vector3.up * 5f) : (val3.point + Vector3.up * (playerHeight * 0.6f)));
				Debug.LogWarning((object)$"[VoidNet] {((Object)this).name} STILL below kill line â€” raycast rescue to {val2}.");
			}
			rb.position = val2;
			rb.linearVelocity = Vector3.zero;
			((Component)this).transform.position = val2;
		}
	}

	// ---------------- PUSH-DASH WINDOW ----------------
	// Set by PlayerThrowing.DoDash when a dash fires. While Time.time <
	// dashUntil, SpeedControl's clamp and ground drag stand aside so the dash
	// velocity survives (SpeedControl otherwise clamps to moveSpeed ~1 m/s at
	// rat scale and kills the dash the frame after it starts).
	[HideInInspector] public float dashUntil;

	/// <summary>Open the dash window: clamp + drag are suspended for
	/// duration seconds (the push dash calls this on the owner).</summary>
	public void OpenDashWindow(float duration) => dashUntil = Time.time + duration;
	    // ---------------- FOOTSTEPS ----------------
    // Timed footstep loop: plays the Footstep sfx every stepInterval seconds
    // while grounded AND moving. Speed-scaled (sprint = faster steps).
    // SILENT unless the Footstep entry has clips assigned in the Inspector.
    [Header("Footsteps")]
    [SerializeField] private float stepIntervalWalk = 0.4f;
    [SerializeField] private float stepIntervalSprint = 0.28f;

    private float _stepTimer;

    private void UpdateFootsteps()
    {
        if (!IsOwner) return; // puppets are heard via the owner's relay

        bool moving = (horizontalInput != 0f || verticalInput != 0f) && grounded && !sliding;
        if (!moving)
        {
            _stepTimer = 0f; // reset so the first step after stopping is instant
            return;
        }

        bool sprinting = Input.GetKey(sprintKey);
        _stepTimer -= Time.deltaTime;
        if (_stepTimer <= 0f)
        {
            _stepTimer = sprinting ? stepIntervalSprint : stepIntervalWalk;
            SfxManager.PlayAt(SfxManager.SfxId.Footstep, transform.position);
        }
    }
private void MovePlayer()
	{
		//IL_0027: Unknown result type (might be due to invalid IL or missing references)
		//IL_0032: Unknown result type (might be due to invalid IL or missing references)
		//IL_003d: Unknown result type (might be due to invalid IL or missing references)
		//IL_0048: Unknown result type (might be due to invalid IL or missing references)
		//IL_004d: Unknown result type (might be due to invalid IL or missing references)
		//IL_0052: Unknown result type (might be due to invalid IL or missing references)
		//IL_00e9: Unknown result type (might be due to invalid IL or missing references)
		//IL_00f4: Unknown result type (might be due to invalid IL or missing references)
		//IL_00fe: Unknown result type (might be due to invalid IL or missing references)
		//IL_006f: Unknown result type (might be due to invalid IL or missing references)
		//IL_0074: Unknown result type (might be due to invalid IL or missing references)
		//IL_007f: Unknown result type (might be due to invalid IL or missing references)
		//IL_0089: Unknown result type (might be due to invalid IL or missing references)
		//IL_009a: Unknown result type (might be due to invalid IL or missing references)
		//IL_011e: Unknown result type (might be due to invalid IL or missing references)
		//IL_0129: Unknown result type (might be due to invalid IL or missing references)
		//IL_0133: Unknown result type (might be due to invalid IL or missing references)
		//IL_013e: Unknown result type (might be due to invalid IL or missing references)
		//IL_00b4: Unknown result type (might be due to invalid IL or missing references)
		//IL_00bf: Unknown result type (might be due to invalid IL or missing references)
		//IL_00c9: Unknown result type (might be due to invalid IL or missing references)
		if (climbingScript.exitingWall || restricted || sliding)
		{
			return;
		}
		moveDirection = orientation.forward * verticalInput + orientation.right * horizontalInput;
		if (OnSlope() && !exitingSlope)
		{
			rb.AddForce(GetSlopeMoveDirection(moveDirection) * moveSpeed * 20f, (ForceMode)0);
			if (rb.linearVelocity.y > 0f)
			{
				rb.AddForce(Vector3.down * moveSpeed * 8f, (ForceMode)0);
			}
		}
		else if (grounded)
		{
			rb.AddForce(moveDirection.normalized * moveSpeed * 10f, (ForceMode)0);
		}
		else if (!grounded)
		{
			rb.AddForce(moveDirection.normalized * moveSpeed * 10f * airMultiplier, (ForceMode)0);
		}
	}

	private void SpeedControl()
	{
		//IL_0069: Unknown result type (might be due to invalid IL or missing references)
		//IL_007e: Unknown result type (might be due to invalid IL or missing references)
		//IL_009e: Unknown result type (might be due to invalid IL or missing references)
		//IL_00a9: Unknown result type (might be due to invalid IL or missing references)
		//IL_00ae: Unknown result type (might be due to invalid IL or missing references)
		//IL_00b5: Unknown result type (might be due to invalid IL or missing references)
		//IL_00c1: Unknown result type (might be due to invalid IL or missing references)
		//IL_00cb: Unknown result type (might be due to invalid IL or missing references)
		//IL_00d1: Unknown result type (might be due to invalid IL or missing references)
		//IL_001f: Unknown result type (might be due to invalid IL or missing references)
		//IL_0024: Unknown result type (might be due to invalid IL or missing references)
		//IL_0043: Unknown result type (might be due to invalid IL or missing references)
		//IL_0048: Unknown result type (might be due to invalid IL or missing references)
		//IL_004b: Unknown result type (might be due to invalid IL or missing references)
		//IL_0056: Unknown result type (might be due to invalid IL or missing references)
		if (sliding)
		{
			return;
		}
		// PUSH-DASH WINDOW: the push dash sets a large horizontal velocity;
		// the clamp here (moveSpeed ~1 at rat scale) strangled it on the very
		// next frame ("dash on ground is barely a dash"). While the dash window
		// is open the clamp stands aside and drag is zeroed - the dash owns the
		// velocity for its duration.
		if (Time.time < dashUntil) { rb.linearDamping = 0f; return; }
		if (OnSlope() && !exitingSlope)
		{
			Vector3 linearVelocity = rb.linearVelocity;
			if (linearVelocity.magnitude > moveSpeed)
			{
				Rigidbody obj = rb;
				linearVelocity = rb.linearVelocity;
				obj.linearVelocity = linearVelocity.normalized * moveSpeed;
			}
		}
		else
		{
			Vector3 val = default(Vector3);
			val = new Vector3(rb.linearVelocity.x, 0f, rb.linearVelocity.z);
			if (val.magnitude > moveSpeed)
			{
				Vector3 val2 = val.normalized * moveSpeed;
				rb.linearVelocity = new Vector3(val2.x, rb.linearVelocity.y, val2.z);
			}
		}
	}

	private void Jump()
	{
		//IL_0013: Unknown result type (might be due to invalid IL or missing references)
		//IL_0028: Unknown result type (might be due to invalid IL or missing references)
		//IL_0032: Unknown result type (might be due to invalid IL or missing references)
		//IL_0048: Unknown result type (might be due to invalid IL or missing references)
		//IL_0053: Unknown result type (might be due to invalid IL or missing references)
		exitingSlope = true;
		rb.linearVelocity = new Vector3(rb.linearVelocity.x, 0f, rb.linearVelocity.z);
		rb.AddForce(((Component)this).transform.up * jumpForce, (ForceMode)1);
	}

	private void ResetJump()
	{
		readyToJump = true;
		exitingSlope = false;
	}

	public bool OnSlope()
	{
		//IL_0006: Unknown result type (might be due to invalid IL or missing references)
		//IL_000b: Unknown result type (might be due to invalid IL or missing references)
		//IL_0030: Unknown result type (might be due to invalid IL or missing references)
		//IL_0041: Unknown result type (might be due to invalid IL or missing references)
		//IL_004c: Unknown result type (might be due to invalid IL or missing references)
		if (Physics.Raycast(((Component)this).transform.position, Vector3.down, out slopeHit, playerHeight * 0.5f + playerHeight * 1f, whatIsGround, QueryTriggerInteraction.UseGlobal))
		{
			float num = Vector3.Angle(Vector3.up, slopeHit.normal);
			if (num < maxSlopeAngle)
			{
				return num != 0f;
			}
			return false;
		}
		return false;
	}

	public Vector3 GetSlopeMoveDirection(Vector3 direction)
	{
		//IL_0000: Unknown result type (might be due to invalid IL or missing references)
		//IL_0007: Unknown result type (might be due to invalid IL or missing references)
		//IL_000c: Unknown result type (might be due to invalid IL or missing references)
		//IL_0011: Unknown result type (might be due to invalid IL or missing references)
		//IL_0014: Unknown result type (might be due to invalid IL or missing references)
		Vector3 val = Vector3.ProjectOnPlane(direction, slopeHit.normal);
		return val.normalized;
	}

	private void TextStuff()
	{
		//IL_0025: Unknown result type (might be due to invalid IL or missing references)
		//IL_003a: Unknown result type (might be due to invalid IL or missing references)
		//IL_0060: Unknown result type (might be due to invalid IL or missing references)
		//IL_0065: Unknown result type (might be due to invalid IL or missing references)
		if (!((Object)(object)text_speed == (Object)null) && !((Object)(object)text_mode == (Object)null))
		{
			Vector3 val = default(Vector3);
			val = new Vector3(rb.linearVelocity.x, 0f, rb.linearVelocity.z);
			float magnitude;
			if (!OnSlope())
			{
				magnitude = val.magnitude;
			}
			else
			{
				Vector3 linearVelocity = rb.linearVelocity;
				magnitude = linearVelocity.magnitude;
			}
			float value = magnitude;
			string text = $"Speed: {Round(value, 1)} / {Round(moveSpeed, 1)}";
			if (text != _lastSpeedText)
			{
				_lastSpeedText = text;
				text_speed.SetText(text);
			}
			string text2 = state.ToString();
			if (text2 != _lastModeText)
			{
				_lastModeText = text2;
				text_mode.SetText(text2);
			}
		}
	}

	public static float Round(float value, int digits)
	{
		float num = Mathf.Pow(10f, (float)digits);
		return Mathf.Round(value * num) / num;
	}


}
















