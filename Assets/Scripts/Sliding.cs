using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Unity.Netcode;

/// <summary>
/// MOMENTUM-BUDGET SLIDE (architecture from the Minecraft momentum mod, scaled
/// to our units).
///
/// THE BIG IDEA: the slide does not fight the Rigidbody. It keeps a single
/// number — slideMomentum (m/s) — and every FixedUpdate it spends a little
/// (friction) and moves the rat by what's left. No friction materials, no
/// damping, no clamps. The decay is scripted and deterministic.
///
/// FLOW:
///   1. Ctrl pressed while moving → StartSlide(): measures current flat speed
///      (smoothed), pushes it through a curved formula (fast starts squeezed
///      toward slideMaxMomentum) — that becomes the starting budget; direction
///      locks to velocity.
///   2. Every FixedUpdate: friction spends budget (ramped: fade-in → free
///      glide → ramp to full); downhill gains budget (capped); velocity =
///      slideDir * momentum (falling speed untouched).
///   3. Budget below slideEndMomentum → crouch. Jump out → fling along
///      slideDir with remaining momentum (slide-jump travel).
///
/// Steering: A/D curves the slide direction slightly (the mod locks direction;
/// ours steers — better for a party game).
/// </summary>
public class Sliding : MonoBehaviour
{
    [Header("References")]
    public Transform orientation;
    public Transform playerObj;
    private Rigidbody rb;
    private PlayerMovementAdvanced pm;

    [Header("Budget (m/s)")]
    [Tooltip("Slide momentum ceiling. Only a long downhill fall approaches this.")]
    public float slideMaxMomentum = 3f;
    [Tooltip("Momentum below this ends the slide into a crouch.")]
    public float slideEndMomentum = 0.3f;

    [Header("Start formula")]
    [Tooltip("How much of the measured start speed survives the curve (mod: 0.93).")]
    [Range(0f, 1f)] public float startSpeedRetention = 0.93f;

    [Header("Friction shape (m/s per second)")]
    [Tooltip("Friction fades in from zero over this many seconds (smooth push-off).")]
    public float frictionFadeInTime = 0.1f;
    [Tooltip("Seconds of FREE GLIDE (no friction) after the fade-in.")]
    public float freeGlideTime = 1.0f;
    [Tooltip("Seconds for friction to ramp from 0 to full after the free glide.")]
    public float frictionRampUpTime = 0.5f;
    [Tooltip("Full friction while grounded.")]
    public float fullGroundFriction = 3f;

    [Header("Downhill gain")]
    [Tooltip("Momentum gained per second while drifting downhill.")]
    public float downhillGainPerSecond = 1.2f;
    [Tooltip("Cap on the downhill gain per second.")]
    public float downhillGainCap = 1.2f;

    [Header("Slide jump")]
    [Tooltip("Base fling momentum when jumping out of a slide.")]
    public float slideJumpBase = 0.6f;
    [Tooltip("Extra fling per remaining momentum.")]
    public float slideJumpPerMomentum = 0.25f;

    [Header("Crouch-jump landing boost")]
    [Tooltip("Jump, hold crouch through the air, land → fall impact converts to slide momentum. Higher = easier to land.")]
    public float landingImpactToMomentum = 1.5f;
    [Tooltip("Max extra momentum the landing boost can add.")]
    public float landingBoostCap = 1.5f;

    [Header("Carry penalty")]
    [Tooltip("Multiplies the STARTING budget (applied once — the mod's double application is a bug-shaped punishment).")]
    [Range(0.1f, 1f)] public float tirednessMultiplier = 1f;

    [Header("Steering")]
    [Tooltip("How fast the slide direction curves toward A/D input (radians/sec).")]
    public float steerRadiansPerSecond = 1.5f;

    [Header("Visuals")]
    public float slideYScale;
    private float startYScale;

    [Header("Input")]
    [Tooltip("Keys that trigger slide/crouch. Any of them works.")]
    public KeyCode[] slideKeys = { KeyCode.LeftControl, KeyCode.C };
    private float horizontalInput;
    private float verticalInput;

    [Header("Slide jump (jump out of a slide)")]
    [Tooltip("Launch speed at/below which a slide-jump counts as 'too slow' — gets the weak hop instead.")]
    public float jumpSpeedThreshold = 1.0f; // below sprint (1.2): 'fast enough' is easier to hit
    [Tooltip("How much of the speed OVER the threshold is added back as kick. Mod: 0.35.")]
    [Range(0f, 1f)] public float jumpSpeedKickScale = 0.35f;
    [Tooltip("Weak fixed hop for slide-jumps launched below the threshold (mod: ~0.1 blocks/tick).")]
    public float weakHopSpeed = 0.9f; // lenient: a slow slide-jump still carries decent speed

    // Jump detection (mod: grounded last tick → airborne now → rising)
    private bool _wasGroundedLastFrame = true;
    private bool _jumpDiagDone;

    // THE BUDGET
    [HideInInspector] public float slideMomentum;      // m/s
    private Vector3 slideDir = Vector3.forward;
    private float slideTime;

    // Start-speed smoothing (mod: 72% running average + 28% instant)
    private readonly List<float> _recentSpeeds = new List<float>();
    private float _smoothedSpeed;

    // Slide physics material (low friction while sliding)
    private PhysicsMaterial _slideMat;
    private PhysicsMaterial _defaultMat;
    private bool _slideMatApplied;
    private CapsuleCollider _capsule;

    // Airborne crouch wish: Ctrl held while airborne — slide starts on touchdown.
    private bool _slideWishAir;

    // NETCODE: any of the slide keys pressed/held/released this frame.
    private bool AnySlideKeyDown => slideKeys.Any(k => Input.GetKeyDown(k));
    private bool AnySlideKeyUp => slideKeys.Any(k => Input.GetKeyUp(k));
    private bool AnySlideKeyHeld => slideKeys.Any(k => Input.GetKey(k));

    /// <summary>Swaps the capsule's physic material: near-zero friction while
    /// sliding (momentum carries), normal while crouched/standing.</summary>
    private void ApplySlidePhysics(bool sliding)
    {
        if (_capsule == null) return;

        if (sliding)
        {
            if (_slideMat == null)
                _slideMat = new PhysicsMaterial("SlideLowFriction")
                {
                    dynamicFriction = 0.05f,
                    staticFriction = 0.05f,
                    frictionCombine = PhysicsMaterialCombine.Minimum
                };
            _defaultMat = _capsule.material;
            _capsule.material = _slideMat;
            _slideMatApplied = true;
        }
        else if (_slideMatApplied)
        {
            if (_defaultMat != null) _capsule.material = _defaultMat;
            _slideMatApplied = false;
        }
    }

    /// <summary>Ends the slide into a crouch (budget spent, key released, or
    /// airborne). Keeps the crouched profile; movement continues via pm.
    /// NETCODE-tutorial mod: also clears pm.crouching when the key is RELEASED —
    /// otherwise the crouch persists forever after a key-release stop (the
    /// stand-up gate in pm expects a key-up edge that already fired mid-slide).
    /// If the key is still HELD, the crouch remains (Apex behavior: stay low
    /// until you let go).</summary>
    private void EndSlide()
    {
        pm.sliding = false;

        // NETCODE-tutorial mod: NO crouch state involvement on slide end. The
        // shared pm.crouching field is a double-writer desync trap (MyInput also
        // owns it) — the earlier stuck-crouch bugs all trace to it. The player
        // simply stands up; the crouched *visual* profile ends too. Simple,
        // stateless, no stuck states possible.
        playerObj.localScale = new Vector3(playerObj.localScale.x, startYScale, playerObj.localScale.z);

        ApplySlidePhysics(false);
    }

    private void Start()
    {
        var netObj = GetComponentInParent<NetworkObject>();
        if (netObj != null && !netObj.IsOwner) { enabled = false; return; }

        rb = GetComponent<Rigidbody>();
        pm = GetComponent<PlayerMovementAdvanced>();
        _capsule = GetComponent<CapsuleCollider>();

        // NETCODE: prefab can't carry scene references — auto-resolve.
        if (orientation == null)
            orientation = transform.Find("Orientation");
        if (orientation == null)
            Debug.LogError("Sliding: no 'Orientation' child found on the player prefab.", this);

        startYScale = playerObj.localScale.y;
    }

    private void Update()
    {
        if (!enabled) return;

        // Start-speed smoothing (mod: 72% running average + 28% instant).
        Vector3 flatVelNow = new Vector3(rb.linearVelocity.x, 0f, rb.linearVelocity.z);
        float instant = flatVelNow.magnitude;
        _recentSpeeds.Add(instant);
        while (_recentSpeeds.Count > 5) _recentSpeeds.RemoveAt(0);
        float avg = 0f;
        foreach (var s in _recentSpeeds) avg += s;
        avg /= _recentSpeeds.Count;
        _smoothedSpeed = avg * 0.72f + instant * 0.28f;

        // GROUND GATE (slam fix): starting a slide mid-air was the slam — the
        // start sequence fires "seat the slide" down-impulse (Vector3.down * 5,
        // Impulse) which, while airborne, repeatedly slammed the jump into the
        // floor in a start→end loop (visible as START/airborne/ended spam after
        // every slide-jump). A slide only starts from the ground, period.
        if (AnySlideKeyDown && !pm.sliding && !pm.crouching && pm.grounded)
        {
            TryStartSlideOrCrouch();
        }

        // AIRBORNE CROUCH WISH (Apex-style): holding Ctrl in the air ARMS the
        // slide for touchdown. Jump → hold crouch → the slide starts the instant
        // you land, converting fall impact into budget (the crouch-jump boost).
        // Without this, Space+Ctrl pressed together = Space wins the race, you
        // leave the ground, and the ground gate blocks the slide forever.
        if (AnySlideKeyHeld && !pm.sliding && !pm.grounded)
            _slideWishAir = true;
        if (!AnySlideKeyHeld)
            _slideWishAir = false;

        if (_slideWishAir && pm.grounded && !pm.sliding && !pm.crouching)
        {
            _slideWishAir = false;
            TryStartSlideOrCrouch();
        }

        // SLIDE-JUMP DETECTION (mod architecture): the mod's server watches the
        // body, not the jump key — grounded last tick, airborne now, moving up,
        // not recently hurt. Our equivalent, using pm's own grounded flag:
        // grounded last frame → airborne this frame → rising.
        // This runs BEFORE the airborne-end check so the slide ends AS a
        // slide-jump (fling along slideDir) instead of decaying into a crouch.
        bool jumpedThisFrame = _wasGroundedLastFrame && !pm.grounded && rb.linearVelocity.y > 0.1f;

        if (pm.sliding && jumpedThisFrame)
        {
            // (slide-jump launch — see below)
        }
        else if (!pm.grounded && rb.linearVelocity.y > 0.1f && !pm.sliding && !_jumpDiagDone)
        {
            // DIAGNOSTIC: a real upward launch happened while NO slide is active.
            // If you pressed Space intending a slide-jump and see THIS instead of
            // SLIDE-JUMP, the slide was already dead when you jumped (budget
            // expired earlier — friction window) or never started.
            _jumpDiagDone = true;
        }
        else if (pm.sliding && pm.grounded)
        {
            _jumpDiagDone = false; // re-arm for the next jump
        }

        if (pm.sliding && jumpedThisFrame)
        {
            // MOD JUMP-OUT: keep the bigger of current speed vs slide momentum.
            // At/above jumpSpeedThreshold: +35% of the amount over the line.
            // Below it: weak fixed hop (mod: ~0.1 blocks/tick — slower than
            // walking; sliding to a near-stop then jumping is actively bad).
            // Vertical velocity is untouched — the jump is the game's normal one.
            Vector3 flatVel = new Vector3(rb.linearVelocity.x, 0f, rb.linearVelocity.z);
            float currentSpeed = flatVel.magnitude;
            float slideSpeed = slideMomentum;
            float launchSpeed = Mathf.Max(currentSpeed, slideSpeed);
            Vector3 launchDir = flatVel.sqrMagnitude > 0.01f ? flatVel.normalized : slideDir;

            if (launchSpeed > jumpSpeedThreshold)
            {
                // fast enough: carry + a little kick over the line
                launchSpeed += (launchSpeed - jumpSpeedThreshold) * jumpSpeedKickScale;
            }
            else
            {
                // too slow: weak fixed hop (mod parity — actively bad to chain)
                launchSpeed = weakHopSpeed;
            }

            // Fling along the slide line; Y already carries the jump.
            // NETCODE-tutorial mod (SLAM FIX): apply the launch AFTER EndSlide —
            // the frame of EndSlide swaps the capsule profile (crouch → stand)
            // and pm's drag handler re-runs; a launch applied BEFORE EndSlide
            // was eaten by that same-frame state churn (slam to ground). The
            // launch below rides the settled state instead.
            rb.linearVelocity = new Vector3(launchDir.x * launchSpeed, rb.linearVelocity.y, launchDir.z * launchSpeed);


            EndSlide(); // slide ends immediately on jump (mod behavior)

            // Re-assert the launch AFTER EndSlide settled the state — this is the
            // velocity the air carries. Without this re-assert, the EndSlide
            // frame's state churn (profile swap + damping change) ate it.
            rb.linearVelocity = new Vector3(launchDir.x * launchSpeed, rb.linearVelocity.y, launchDir.z * launchSpeed);
        }

        if (pm.sliding && !pm.grounded)
        {
            // NETCODE-tutorial mod: sliding does NOT end because you're airborne
            // — hopping off a ledge (or landing a jump with the key held) keeps
            // the slide going at air friction. Only a slide-JUMP ends the slide
            // deliberately (block above). This is now a passive observer: the
            // old version called EndSlide() here every airborne frame, which
            // both killed the mid-air carry and re-armed TryStartSlideOrCrouch
            // next frame (the start→end→start slam loop).
        }

        if (pm.sliding && !AnySlideKeyHeld)
        {
            EndSlide(); // key released — stand up fully (no crouch state — see EndSlide)
        }

        // NETCODE-tutorial mod: crouch-state cleanup — MyInput also writes
        // pm.crouching (double-writer field), so a stale TRUE can persist after
        // every stand path restored the visual scale. This line keeps the state
        // in sync with the ACTUAL profile: crouched scale = true, normal = false.
        // Kills the stuck-crouch class for ALL writers, permanently.
        pm.crouching = playerObj.localScale.y < startYScale;

        // Jump-detection bookkeeping: record this frame's grounded state so next
        // frame's "grounded last frame → airborne now → rising" test is real.
        // (Was declared but never written — the first half of the mod's
        // four-part jump test was permanently stale-true.)
        _wasGroundedLastFrame = pm.grounded;
    }

    private void TryStartSlideOrCrouch()
    {
        // START FORMULA (mod): smoothed speed → curve → retention → tiredness.
        float start = _smoothedSpeed;
        start = Mathf.Sqrt(start) * Mathf.Sqrt(slideMaxMomentum); // curved: slow cut, fast squeezed
        start = Mathf.Min(start, slideMaxMomentum);               // hard ceiling
        start *= startSpeedRetention;                             // sliding scrubs a little
        start *= tirednessMultiplier;                             // carry penalty (once)

        // CROUCH-JUMP LANDING BOOST: if this slide start follows a landing while
        // crouch was held through the air, convert fall impact into extra budget
        // (the "jump → crouch on landing → faster slide" technique). Capped.
        if (_slideWishAir && pm.LastFallImpactSpeed > 0.1f)
        {
            float boost = Mathf.Min(pm.LastFallImpactSpeed * landingImpactToMomentum, landingBoostCap);
            start = Mathf.Min(start + boost, slideMaxMomentum);
        }


        Vector3 flatVel = new Vector3(rb.linearVelocity.x, 0f, rb.linearVelocity.z);
        slideDir = flatVel.sqrMagnitude > 0.01f ? flatVel.normalized : orientation.forward;

        if (start <= slideEndMomentum)
        {
            // Too slow for a real slide — no budget, no state change. The player
            // just keeps walking (no crouch-state involvement at all).
            return;
        }

        // GO: set the budget; the Rigidbody executes it in FixedUpdate.
        slideMomentum = start;
        slideTime = 0f;
        pm.sliding = true;
        ApplySlidePhysics(true);
        playerObj.localScale = new Vector3(playerObj.localScale.x, slideYScale, playerObj.localScale.z);
        rb.linearVelocity = new Vector3(slideDir.x * slideMomentum, rb.linearVelocity.y, slideDir.z * slideMomentum);
        rb.AddForce(Vector3.down * 5f, ForceMode.Impulse); // seat the slide
        SfxManager.PlayAt(SfxManager.SfxId.Slide, transform.position); // positional — everyone hears the slide start
    }

    private void FixedUpdate()
    {
        if (!pm.sliding) return;

        // Advance the slide clock (drives the friction curve).
        slideTime += Time.fixedDeltaTime;

        // 1) FRICTION — ramped shape: fade-in → free glide → ramp to full.
        float friction = CurrentFriction();

#if UNITY_EDITOR
        // DEBUG: budget telemetry — trace the slide's life.
        if (Time.frameCount % 10 == 0)
#endif

        // 2) DOWNHILL GAIN — capped momentum income while descending.
        if (rb.linearVelocity.y < -0.1f)
        {
            float gain = Mathf.Min(-rb.linearVelocity.y * downhillGainPerSecond, downhillGainCap);
            slideMomentum += gain * Time.fixedDeltaTime;
        }

        // Spend the budget.
        slideMomentum = Mathf.Max(0f, slideMomentum - friction * Time.fixedDeltaTime);

#if UNITY_EDITOR
        // DEBUG: budget telemetry — trace the slide's life.
        if (Time.frameCount % 10 == 0)
#endif

        // Cap (only a long fall approaches this).
        slideMomentum = Mathf.Min(slideMomentum, slideMaxMomentum);

        // Execute: velocity = dir * momentum (Y untouched — slopes/jumps natural).
        // SAFETY: skip execution when the budget is spent — otherwise the last
        // momentum value keeps re-pinning velocity every frame (infinite slide).
        if (slideMomentum > 0f)
        {
            rb.linearVelocity = new Vector3(
                slideDir.x * slideMomentum,
                rb.linearVelocity.y,
                slideDir.z * slideMomentum);
        }

        // Budget spent → crouch.
        if (slideMomentum <= slideEndMomentum)
        {
            slideMomentum = 0f; // fully spent — no residual re-pinning
            EndSlideToCrouch();
        }
    }

    /// <summary>Friction curve: fade-in → free glide → ramp to full.</summary>
    private float CurrentFriction()
    {
        float t = slideTime;
        float fadeInEnd = frictionFadeInTime;
        float glideEnd = fadeInEnd + freeGlideTime;
        float rampEnd = glideEnd + frictionRampUpTime;

        if (t < fadeInEnd) return Mathf.Lerp(0f, fullGroundFriction, t / fadeInEnd);
        if (t < glideEnd) return 0f;
        if (t < rampEnd) return Mathf.Lerp(0f, fullGroundFriction, (t - glideEnd) / frictionRampUpTime);
        return fullGroundFriction;
    }

    /// <summary>Budget spent → end the slide. NETCODE-tutorial mod: NO crouch
    /// state — the player simply returns to normal movement. The shared
    /// pm.crouching field was a desync trap (double-writer with MyInput).
    /// Standing is the safe default: the player regains full speed instantly.</summary>
    private void EndSlideToCrouch()
    {
        pm.sliding = false;
        ApplySlidePhysics(false);
        playerObj.localScale = new Vector3(playerObj.localScale.x, startYScale, playerObj.localScale.z);
    }
}
