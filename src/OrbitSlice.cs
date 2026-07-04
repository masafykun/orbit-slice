using System.Collections.Generic;
using UnityEngine;

// ORBIT SLICE — a one-tap 3D knife game (Knife Hit family), distinct from the studio's other two:
//   * blade-circus: you STICK knives into a wheel and must avoid your own stuck blades.
//   * spin-gate:    you THREAD a knife through a moving GAP to shatter a core behind it.
//   * orbit-slice:  you SLICE fruit riding a spinning rotor — a GO / NO-GO timing read.
//
// A neon rotor spins under a spotlight. Ripe GEMS (and rare GOLD ones) orbit its rim past a fixed
// STRIKE ZONE at the bottom, nearest the launcher. The ONLY control is FLICK (tap / click / Space / Up):
// a knife jabs up into the strike zone and SLICES whatever gem is passing — the gem bursts into two
// tumbling halves, +score, and consecutive clean slices climb a pentatonic COMBO. Miss the fruit and
// hit empty air = WHIFF (combo resets). But black SPIKE-BOMBS also ride the rotor: flick when a bomb is
// in the window and it DETONATES = GAME OVER. As speed ramps, timing a slice next to a bomb gets scary
// (flight-time drift can swap fruit for bomb) = pure risk/greed. Combo>=8 lights FEVER (score x2 + gold
// bloom + a wider, more forgiving strike window). Death is ONLY the bomb: reading the ring is the game.
//
// Built entirely in code (CreatePrimitive + procedural placement) so it renders reliably in WebGL with
// engine-code stripping disabled. NO Rigidbody/colliders: the rotor is pure Transform rotation and every
// hit is an angular test in the rotor's own rotating frame. Coexists with the permanent Juice & AutoShot.
public class OrbitSlice : MonoBehaviour
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        Application.runInBackground = true;
        var go = new GameObject("__OrbitSlice");
        go.AddComponent<OrbitSlice>();
        DontDestroyOnLoad(go);
    }

    // ---------------------------------------------------------------- tuning
    const float R = 1.95f;                                 // rotor radius
    const float WHEEL_Y = 1.85f;
    static readonly Vector3 WHEEL_POS = new Vector3(0f, WHEEL_Y, 0f);
    const float RIM_R = R * 0.80f;                         // radius at which gems orbit (1.56)
    const float ITEM_Z = -0.62f;                           // gems sit in front of the rotor face
    const float KNIFE_Z = -0.80f;                          // knife plane (in front of gems)
    const int SLOTS = 12;                                  // discrete mount points, 30 deg apart
    const float SLOT_DEG = 360f / SLOTS;

    const float KNIFE_TIP = 1.02f;                         // pivot -> tip distance (knife points up)
    const float FLY_SPEED = 24f;                           // knife jab speed (units/s)
    const float STRIKE_Y = WHEEL_Y - RIM_R;                // world Y where the tip meets the bottom gem
    const float SPAWN_Y = STRIKE_Y - KNIFE_TIP - 0.95f;    // ready-knife rest pivot Y
    const float STICK_Y = STRIKE_Y - KNIFE_TIP;            // pivot Y at which the tip reaches the rim

    const float GOOD_WIN = 13.5f;                          // slice tolerance (deg from bottom)
    const float PERFECT_WIN = 4.6f;                         // dead-centre bonus window
    const int FEVER_COMBO = 8;                             // combo needed to light FEVER

    // ---------------------------------------------------------------- scene refs
    Transform camT; Camera camComp;
    Transform rotorT;                 // spins about Z; slots are children so gems orbit
    Transform flyKnifeT;              // the single in-flight / ready knife (world space)
    Transform strikeHintT, launchGlowT;
    TextMesh hudScore, hudBest, hudLevel, comboText, bannerText, hintText, feverText, dbg;
    Transform chargeFill, chargeBg;   // top FEVER charge strip

    Material steelMat, handleMat, boltMat, rotorBody, rotorFace, hubMat, spokeMat,
             bombCore, bombSpike, bombFuse, bombRing, goldMat, glowMat, stripBg, stripFill;
    Material[] gemMats;               // vivid fruit-gem colours
    Color[] gemCols;

    // ---------------------------------------------------------------- run state
    enum State { Playing, Dead }
    State state = State.Playing;
    enum Throw { Ready, Flying, Return }
    Throw thr = Throw.Ready;

    int score, best, combo, bestCombo, level, slicesThisLevel;
    bool attract = true;              // auto-demo until first real input
    bool showDbg, fever;
    float feverTint;                  // 0..1 gold-bloom amount

    // rotor spin model: angVel(t) = dir*(base + amp*sin(t*freq))
    float logAngle, spinBase, spinAmp, spinFreq, spinDir, spinT;

    float flyY, deathTimer, comboFlash, whiffFlash, bannerTimer, spawnTimer;
    string lastGrade = "";

    // ---- items on the rim ----
    // kind: 0 empty, 1 fruit, 2 gold, 3 bomb
    class Slot
    {
        public Transform root;        // orbits with rotor at its fixed local angle
        public Transform gemPivot;    // spins for sparkle
        public Transform bombPivot;
        public MeshRenderer gemMr;    // recoloured per-fruit
        public MeshRenderer bombCoreMr;
        public float ang;             // fixed local angle (deg)
        public int kind, colorIdx;
        public bool inStrike;         // has this item entered the bottom strike window this pass?
        public int passCount;         // bombs: how many times ridden safely past the strike
    }
    readonly Slot[] slots = new Slot[SLOTS];

    // ---- slice halves fx pool ----
    class Half { public Transform t; public MeshRenderer mr; public Vector3 vel, spin; public float life; public bool alive; }
    readonly List<Half> halves = new List<Half>();
    const int HALF_POOL = 24;
    int halfCursor;

    // HUD layout (aspect-adaptive)
    float hudScale = 1f, halfH = 2.7f, halfW = 4.6f, hudPf = 1f;
    bool portraitHud;
    const float HUD_Z = 6.5f;

    // ===================================================================== boot
    void Start()
    {
        foreach (var c in FindObjectsByType<Camera>(FindObjectsSortMode.None)) Destroy(c.gameObject);
        foreach (var l in FindObjectsByType<Light>(FindObjectsSortMode.None)) Destroy(l.gameObject);
        // kill any stray default MeshRenderers baked into the built scene (leftover Cube etc.)
        foreach (var mr in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
            if (mr.gameObject.name == "Cube" || mr.gameObject.name == "Sphere" || mr.gameObject.name == "Plane")
                Destroy(mr.gameObject);

        best = PlayerPrefs.GetInt("orbitslice_best", 0);
        bestCombo = PlayerPrefs.GetInt("orbitslice_bestcombo", 0);

        BuildMaterials();
        BuildEnvironment();
        BuildCamera();
        BuildRotor();
        BuildSlots();
        BuildKnife();
        BuildHalves();
        BuildHud();

        NewGame(true);
    }

    // ===================================================================== materials
    static Material Mat(Color c, float metallic = 0f, float smooth = 0.3f, bool emissive = false, float emi = 0.8f, float alpha = 1f)
    {
        var sh = Shader.Find("Universal Render Pipeline/Lit");
        if (sh == null) sh = Shader.Find("Standard");
        var m = new Material(sh);
        c.a = alpha;
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        if (m.HasProperty("_Color")) m.SetColor("_Color", c);
        if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", metallic);
        if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", smooth);
        if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", smooth);
        if (emissive && m.HasProperty("_EmissionColor")) { m.EnableKeyword("_EMISSION"); m.SetColor("_EmissionColor", c * emi); }
        if (alpha < 1f) SetTransparent(m, c);
        return m;
    }

    static void SetTransparent(Material m, Color c)
    {
        if (m.HasProperty("_Surface")) m.SetFloat("_Surface", 1f);
        m.SetFloat("_Blend", 0f);
        if (m.HasProperty("_SrcBlend")) m.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
        if (m.HasProperty("_DstBlend")) m.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
        if (m.HasProperty("_ZWrite")) m.SetInt("_ZWrite", 0);
        m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        m.DisableKeyword("_ALPHATEST_ON");
        m.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
    }

    void BuildMaterials()
    {
        steelMat  = Mat(new Color(0.88f, 0.92f, 0.99f), 0.30f, 0.68f);
        handleMat = Mat(new Color(0.16f, 0.30f, 0.56f), 0.10f, 0.45f);
        boltMat   = Mat(new Color(0.98f, 0.84f, 0.36f), 0.70f, 0.80f, true, 0.5f);
        rotorBody = Mat(new Color(0.18f, 0.22f, 0.34f), 0.20f, 0.45f);
        rotorFace = Mat(new Color(0.12f, 0.15f, 0.26f), 0.10f, 0.35f);
        hubMat    = Mat(new Color(0.30f, 0.85f, 0.95f), 0.20f, 0.6f, true, 1.0f);
        spokeMat  = Mat(new Color(0.28f, 0.60f, 0.90f), 0.10f, 0.5f, true, 0.7f);

        goldMat   = Mat(new Color(1f, 0.80f, 0.22f), 0.35f, 0.75f, true, 1.4f);
        glowMat   = Mat(new Color(1f, 0.92f, 0.55f, 0.16f), 0f, 0.2f, true, 1.0f, 0.16f);

        bombCore  = Mat(new Color(0.06f, 0.06f, 0.09f), 0.35f, 0.55f);
        bombSpike = Mat(new Color(0.10f, 0.10f, 0.14f), 0.45f, 0.6f);
        bombFuse  = Mat(new Color(1f, 0.24f, 0.16f), 0.1f, 0.5f, true, 2.2f);
        bombRing  = Mat(new Color(1f, 0.18f, 0.12f, 0.5f), 0f, 0.3f, true, 1.4f, 0.5f);

        stripBg   = Mat(new Color(0.10f, 0.12f, 0.20f, 0.55f), 0f, 0.2f, false, 0f, 0.55f);
        stripFill = Mat(new Color(1f, 0.62f, 0.22f), 0f, 0.4f, true, 1.6f);

        gemCols = new Color[] {
            new Color(0.20f, 0.95f, 0.85f),   // teal
            new Color(0.55f, 1.00f, 0.35f),   // lime
            new Color(1.00f, 0.35f, 0.72f),   // pink
            new Color(0.65f, 0.45f, 1.00f),   // violet
            new Color(1.00f, 0.55f, 0.20f),   // orange
        };
        gemMats = new Material[gemCols.Length];
        for (int i = 0; i < gemCols.Length; i++) gemMats[i] = Mat(gemCols[i], 0.20f, 0.6f, true, 1.15f);
    }

    static GameObject Prim(PrimitiveType pt, Transform parent, Vector3 lpos, Vector3 lscale, Material shared)
    {
        var g = GameObject.CreatePrimitive(pt);
        var col = g.GetComponent<Collider>(); if (col != null) Destroy(col);
        g.transform.SetParent(parent, false);
        g.transform.localPosition = lpos;
        g.transform.localScale = lscale;
        g.GetComponent<Renderer>().sharedMaterial = shared;
        return g;
    }

    // ===================================================================== environment
    void BuildEnvironment()
    {
        var sun = new GameObject("Sun").AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.color = new Color(1f, 0.96f, 0.90f);
        sun.intensity = 1.05f;
        sun.transform.rotation = Quaternion.Euler(40f, -18f, 0f);
        sun.shadows = LightShadows.None;

        var spot = new GameObject("Spot").AddComponent<Light>();
        spot.type = LightType.Spot;
        spot.color = new Color(0.85f, 0.92f, 1f);
        spot.intensity = 2.4f;
        spot.range = 30f; spot.spotAngle = 64f;
        spot.transform.position = new Vector3(0.2f, 8.0f, -7.2f);
        spot.transform.rotation = Quaternion.Euler(46f, -1.5f, 0f);

        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
        RenderSettings.ambientSkyColor = new Color(0.26f, 0.30f, 0.48f);
        RenderSettings.ambientEquatorColor = new Color(0.18f, 0.20f, 0.32f);
        RenderSettings.ambientGroundColor = new Color(0.06f, 0.07f, 0.12f);

        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogColor = new Color(0.05f, 0.06f, 0.12f);
        RenderSettings.fogStartDistance = 16f;
        RenderSettings.fogEndDistance = 54f;

        var back = Prim(PrimitiveType.Cube, null, Vector3.zero, new Vector3(80f, 50f, 0.6f),
            Mat(new Color(0.08f, 0.09f, 0.17f), 0.0f, 0.1f));
        back.transform.position = new Vector3(0, 5f, 9f);

        // faint concentric guide rings far behind, for depth
        for (int i = 1; i <= 3; i++)
        {
            var ring = Prim(PrimitiveType.Cylinder, null, Vector3.zero, new Vector3(R * (2.2f + i * 1.4f), 0.02f, R * (2.2f + i * 1.4f)),
                Mat(new Color(0.16f, 0.22f, 0.40f, 0.25f), 0f, 0.2f, true, 0.4f, 0.25f));
            ring.transform.position = new Vector3(0, WHEEL_Y, 5.2f);
            ring.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
        }

        // ground grid strip far below (subtle floor presence)
        var floor = Prim(PrimitiveType.Cube, null, Vector3.zero, new Vector3(60f, 0.3f, 24f),
            Mat(new Color(0.07f, 0.09f, 0.16f), 0.0f, 0.15f));
        floor.transform.position = new Vector3(0, -4.6f, 5f);
    }

    void BuildCamera()
    {
        var cgo = new GameObject("MainCamera");
        cgo.tag = "MainCamera";
        camComp = cgo.AddComponent<Camera>();
        camComp.clearFlags = CameraClearFlags.SolidColor;
        camComp.backgroundColor = new Color(0.04f, 0.05f, 0.11f);
        camComp.fieldOfView = 47f;
        camComp.farClipPlane = 130f;
        cgo.AddComponent<AudioListener>();
        camT = cgo.transform;
        camT.rotation = Quaternion.Euler(1.5f, 0f, 0f);
        UpdateCameraRig();
    }

    // Pull back just enough that the whole rotor + orbiting gems + launcher fit the width on any aspect,
    // so a tall phone doesn't clip the sides; stay punchy on wide screens.
    void UpdateCameraRig()
    {
        if (camComp == null || camT == null) return;
        float aspect = Mathf.Max(0.3f, camComp.aspect);
        float halfVtan = Mathf.Tan(camComp.fieldOfView * 0.5f * Mathf.Deg2Rad);
        const float TARGET_HALF_W = 2.95f;
        float dist = TARGET_HALF_W / Mathf.Max(0.05f, halfVtan * aspect);
        dist = Mathf.Clamp(dist, 9.6f, 15.0f);
        camT.position = new Vector3(0f, WHEEL_Y - 0.25f, -dist);
    }

    // ===================================================================== rotor
    void BuildRotor()
    {
        rotorT = new GameObject("Rotor").transform;
        rotorT.position = WHEEL_POS;

        // body disk
        var body = Prim(PrimitiveType.Cylinder, rotorT, new Vector3(0, 0, 0.06f), new Vector3(R * 2f, 0.30f, R * 2f), rotorBody);
        body.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
        // darker inset face
        var face = Prim(PrimitiveType.Cylinder, rotorT, new Vector3(0, 0, -0.10f), new Vector3(R * 1.72f, 0.06f, R * 1.72f), rotorFace);
        face.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);

        // glowing hub
        var hub = Prim(PrimitiveType.Sphere, rotorT, new Vector3(0, 0, -0.22f), Vector3.one * 0.6f, hubMat);
        hub.transform.localScale = new Vector3(0.6f, 0.6f, 0.4f);

        // spokes to the rim (visual motion cue)
        for (int i = 0; i < 6; i++)
        {
            var sp = Prim(PrimitiveType.Cube, rotorT, new Vector3(0, 0, -0.16f), new Vector3(0.07f, R * 1.55f, 0.05f), spokeMat);
            sp.transform.localRotation = Quaternion.Euler(0, 0, i * 30f);
        }
        // rim bolts
        for (int i = 0; i < 12; i++)
        {
            float a = i * 30f * Mathf.Deg2Rad;
            Prim(PrimitiveType.Sphere, rotorT, new Vector3(Mathf.Cos(a) * R * 0.96f, Mathf.Sin(a) * R * 0.96f, -0.12f),
                Vector3.one * 0.13f, boltMat);
        }
    }

    // ===================================================================== slots (orbiting mounts)
    void BuildSlots()
    {
        for (int i = 0; i < SLOTS; i++)
        {
            float ang = i * SLOT_DEG;
            var root = new GameObject("Slot" + i).transform;
            root.SetParent(rotorT, false);
            root.localPosition = LocalDir(ang) * RIM_R + new Vector3(0, 0, ITEM_Z);

            // fruit gem (faceted look via a squashed, rotated cube + tip)
            var gp = new GameObject("gem").transform; gp.SetParent(root, false);
            var gem = Prim(PrimitiveType.Cube, gp, Vector3.zero, new Vector3(0.46f, 0.46f, 0.46f), gemMats[0]);
            gem.transform.localRotation = Quaternion.Euler(45f, 0f, 45f);
            var gemMr = gem.GetComponent<MeshRenderer>();
            // little leaf/stem accent
            Prim(PrimitiveType.Cube, gp, new Vector3(0f, 0.30f, 0f), new Vector3(0.06f, 0.18f, 0.06f),
                Mat(new Color(0.30f, 0.7f, 0.35f), 0.1f, 0.4f));

            // bomb (black spiky sphere + red fuse core + warning ring)
            var bp = new GameObject("bomb").transform; bp.SetParent(root, false);
            var bcore = Prim(PrimitiveType.Sphere, bp, Vector3.zero, Vector3.one * 0.48f, bombCore);
            var bcoreMr = bcore.GetComponent<MeshRenderer>();
            for (int s = 0; s < 8; s++)
            {
                float sa = s * 45f * Mathf.Deg2Rad;
                var spk = Prim(PrimitiveType.Cube, bp, new Vector3(Mathf.Cos(sa) * 0.30f, Mathf.Sin(sa) * 0.30f, 0f),
                    new Vector3(0.12f, 0.26f, 0.12f), bombSpike);
                spk.transform.localRotation = Quaternion.Euler(0, 0, s * 45f);
            }
            Prim(PrimitiveType.Sphere, bp, new Vector3(0, 0, -0.16f), Vector3.one * 0.22f, bombFuse); // glowing core
            var ring = Prim(PrimitiveType.Quad, bp, new Vector3(0, 0, 0.24f), Vector3.one * 1.15f, bombRing);
            bp.gameObject.SetActive(false);

            slots[i] = new Slot { root = root, gemPivot = gp, bombPivot = bp, gemMr = gemMr, bombCoreMr = bcoreMr, ang = ang, kind = 0 };
            SetSlotKind(slots[i], 0, 0);
        }
    }

    void SetSlotKind(Slot s, int kind, int colorIdx)
    {
        s.kind = kind; s.colorIdx = colorIdx;
        bool gem = kind == 1 || kind == 2;
        s.gemPivot.gameObject.SetActive(gem);
        s.bombPivot.gameObject.SetActive(kind == 3);
        if (kind == 1) { s.gemMr.sharedMaterial = gemMats[colorIdx]; s.gemPivot.localScale = Vector3.one; }
        else if (kind == 2) { s.gemMr.sharedMaterial = goldMat; s.gemPivot.localScale = Vector3.one * 1.18f; }
        s.inStrike = false; s.passCount = 0;
    }

    // ===================================================================== knife
    void BuildKnife()
    {
        var root = new GameObject("FlyKnife").transform;
        // blade points +Y (up). tip near +KNIFE_TIP, handle below.
        Prim(PrimitiveType.Cube, root, new Vector3(0, 0.55f, 0), new Vector3(0.15f, 0.80f, 0.08f), steelMat);   // blade
        Prim(PrimitiveType.Cube, root, new Vector3(0, KNIFE_TIP, 0), new Vector3(0.045f, 0.24f, 0.045f), steelMat); // tip
        Prim(PrimitiveType.Cube, root, new Vector3(0, 0.10f, 0), new Vector3(0.34f, 0.10f, 0.16f), boltMat);    // guard
        Prim(PrimitiveType.Cube, root, new Vector3(0, -0.45f, 0), new Vector3(0.19f, 0.85f, 0.19f), handleMat); // handle
        Prim(PrimitiveType.Sphere, root, new Vector3(0, -0.92f, 0), Vector3.one * 0.21f, boltMat);              // pommel
        flyKnifeT = root;
        flyKnifeT.position = new Vector3(0, SPAWN_Y, KNIFE_Z);

        strikeHintT = Prim(PrimitiveType.Quad, null, Vector3.zero, new Vector3(1.0f, 0.5f, 1f), glowMat).transform;
        strikeHintT.position = new Vector3(0, STRIKE_Y, ITEM_Z + 0.1f);
        launchGlowT = Prim(PrimitiveType.Quad, null, Vector3.zero, new Vector3(0.7f, 1.9f, 1f),
            Mat(new Color(0.4f, 0.8f, 1f, 0.14f), 0f, 0.2f, true, 1.0f, 0.14f)).transform;
        launchGlowT.position = new Vector3(0, SPAWN_Y, KNIFE_Z + 0.1f);
    }

    void BuildHalves()
    {
        for (int i = 0; i < HALF_POOL; i++)
        {
            var g = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var col = g.GetComponent<Collider>(); if (col != null) Destroy(col);
            g.name = "Half";
            g.transform.localScale = new Vector3(0.24f, 0.30f, 0.16f);
            var mr = g.GetComponent<MeshRenderer>();
            mr.sharedMaterial = gemMats[0];
            g.SetActive(false);
            halves.Add(new Half { t = g.transform, mr = mr, alive = false });
        }
    }

    // ===================================================================== game lifecycle
    void NewGame(bool boot)
    {
        state = State.Playing;
        thr = Throw.Ready;
        score = 0; combo = 0; level = 1; slicesThisLevel = 0;
        fever = false; feverTint = 0f;
        logAngle = 0f; spinT = 0f;
        ApplyLevel(1);
        wheelRotationReset();

        for (int i = 0; i < SLOTS; i++) SetSlotKind(slots[i], 0, 0);
        // seed a friendly opening ring: a few fruit spread out, no bombs yet
        int seed = 5;
        for (int k = 0; k < seed; k++)
        {
            int idx = (k * 2 + 1) % SLOTS;   // spread around
            SetSlotKind(slots[idx], 1, Random.Range(0, gemCols.Length));
        }

        flyY = SPAWN_Y;
        flyKnifeT.gameObject.SetActive(true);
        flyKnifeT.position = new Vector3(0, flyY, KNIFE_Z);
        flyKnifeT.rotation = Quaternion.identity;
        spawnTimer = 0f;

        hudScore.gameObject.SetActive(true);
        hudBest.gameObject.SetActive(true);
        hudLevel.gameObject.SetActive(true);
        comboText.text = ""; feverText.text = "";
        RefreshHud();
        if (boot) Banner("ORBIT SLICE", new Color(0.4f, 0.95f, 1f), 1.2f);
        else Banner("LEVEL 1", new Color(0.4f, 0.95f, 1f), 1.0f);
    }

    void wheelRotationReset() { rotorT.localRotation = Quaternion.identity; }

    void ApplyLevel(int lv)
    {
        level = lv;
        float t = Mathf.Clamp01((lv - 1) / 11f);
        spinBase = Mathf.Lerp(46f, 150f, t);
        spinAmp = (lv >= 3) ? Mathf.Lerp(10f, 66f, t) : 0f;
        spinFreq = Random.Range(0.55f, 1.25f);
        if (lv <= 2) spinDir = 1f;
        else if (Random.value < 0.4f) spinDir = -spinDir; // occasionally reverse on level-up
    }

    // spawn cadence + bomb ratio scale with level
    float SpawnInterval() => Mathf.Lerp(0.80f, 0.40f, Mathf.Clamp01((level - 1) / 11f));
    float BombChance() => Mathf.Clamp(0.10f + level * 0.04f, 0f, 0.45f);
    int TargetFilled() => Mathf.Clamp(6 + level / 2, 6, 10);
    // keep a steady bomb presence so the go/no-go read is constant, not occasional
    int WantBombs() => level >= 5 ? 2 : (level >= 2 ? 1 : 0);

    // ===================================================================== input
    bool FlickPressed()
    {
        if (Input.GetKeyDown(KeyCode.Space) || Input.GetKeyDown(KeyCode.UpArrow) || Input.GetKeyDown(KeyCode.W)) return true;
        if (Input.GetMouseButtonDown(0)) return true;
        for (int i = 0; i < Input.touchCount; i++)
            if (Input.GetTouch(i).phase == TouchPhase.Began) return true;
        return false;
    }

    // ===================================================================== main loop
    void Update()
    {
        float dt = Time.deltaTime;
        if (dt > 0.05f) dt = 0.05f;

        if (Input.GetKeyDown(KeyCode.F1)) { showDbg = !showDbg; dbg.gameObject.SetActive(showDbg); }

        bool pressed = FlickPressed();
        if (pressed && attract) { attract = false; pressed = false; }  // first tap just wakes it

        // spin the rotor
        spinT += dt;
        float angVel = spinDir * (spinBase + spinAmp * Mathf.Sin(spinT * spinFreq));
        logAngle += angVel * dt;
        rotorT.localRotation = Quaternion.Euler(0, 0, logAngle);

        // sparkle-spin gems + pulse bombs
        for (int i = 0; i < SLOTS; i++)
        {
            var s = slots[i];
            if (s.kind == 1 || s.kind == 2) s.gemPivot.Rotate(0f, 60f * dt, 0f, Space.Self);
            else if (s.kind == 3)
            {
                float p = 0.8f + 0.2f * Mathf.Sin(Time.time * 9f);
                if (s.bombCoreMr) { } // core stays dark; fuse child glows by material (static) — pulse via scale
                s.bombPivot.localScale = Vector3.one * p;
            }
        }

        switch (state)
        {
            case State.Playing: TickPlaying(dt, pressed, angVel); break;
            case State.Dead: TickDead(dt, pressed); break;
        }

        UpdateHalves(dt);
        if (comboFlash > 0f) comboFlash -= dt * 2.2f;
        if (whiffFlash > 0f) whiffFlash -= dt * 3f;
        feverTint = Mathf.MoveTowards(feverTint, fever ? 1f : 0f, dt * 3f);
        ApplyFeverVisual();
        TickBanner(dt);
        UpdateCameraRig();
        AdjustHud();
        RefreshChargeStrip();
        if (showDbg) UpdateDbg(angVel);
    }

    void TickPlaying(float dt, bool pressed, float angVel)
    {
        // maintain the ring: periodically fill empty slots (in the upper arc, away from strike) with fruit/bombs
        spawnTimer -= dt;
        if (spawnTimer <= 0f)
        {
            spawnTimer = SpawnInterval();
            MaybeSpawn();
        }

        // a bomb that safely rides past the bottom strike (not flicked at) defuses — rewards the dodge,
        // keeps the ring churning, and prevents bombs from accumulating to the fill cap. Tracking runs
        // every frame (so prevSigned stays fresh) but only fires while the knife isn't mid-resolve.
        CheckBombPasses(thr != Throw.Flying);

        bool fire = pressed;
        if (attract && thr == Throw.Ready) fire = AutoShouldFlick(angVel);

        if (thr == Throw.Ready)
        {
            flyY = SPAWN_Y + Mathf.Sin(Time.time * 5f) * 0.04f;
            flyKnifeT.position = new Vector3(0, flyY, KNIFE_Z);
            flyKnifeT.rotation = Quaternion.identity;
            launchGlowT.gameObject.SetActive(true);
            float pulse = 1f + Mathf.Sin(Time.time * 7f) * 0.12f;
            launchGlowT.localScale = new Vector3(0.7f, 1.9f * pulse, 1f);
            if (fire) { thr = Throw.Flying; Juice.Blip(560f, 0.045f, 0.26f); }
        }
        else if (thr == Throw.Flying)
        {
            launchGlowT.gameObject.SetActive(false);
            flyY += FLY_SPEED * dt;
            flyKnifeT.position = new Vector3(0, flyY, KNIFE_Z);
            if (flyY >= STICK_Y) Resolve();
        }
        else // Return
        {
            flyY -= FLY_SPEED * 1.4f * dt;
            flyKnifeT.position = new Vector3(0, flyY, KNIFE_Z);
            if (flyY <= SPAWN_Y) { flyY = SPAWN_Y; thr = Throw.Ready; }
        }
    }

    void MaybeSpawn()
    {
        int filled = 0;
        for (int i = 0; i < SLOTS; i++) if (slots[i].kind != 0) filled++;
        if (filled >= TargetFilled()) return;

        // choose an empty slot currently in the UPPER arc (far from the bottom strike) so items appear
        // with time to read them before they orbit down.
        float contact = ContactLocalAngle();
        int best = -1; float bestDist = -1f;
        for (int i = 0; i < SLOTS; i++)
        {
            if (slots[i].kind != 0) continue;
            float d = AngDiff(slots[i].ang, contact);   // distance of this slot from the bottom strike, in local frame
            if (d > bestDist) { bestDist = d; best = i; }
        }
        if (best < 0) return;
        // don't drop anything right on top of the strike window
        if (bestDist < 60f) return;

        int bombCount = 0;
        for (int i = 0; i < SLOTS; i++) if (slots[i].kind == 3) bombCount++;

        // top up to the wanted bomb count; otherwise roll the per-spawn bomb chance — but hard-cap the total
        // so the ring never turns into a bomb field with too few fruit to chain.
        int maxBombs = Mathf.Min(2 + level / 3, 4);
        bool bomb = level >= 2 && bombCount < maxBombs && (bombCount < WantBombs() || Random.value < BombChance());
        if (bomb)
        {
            SetSlotKind(slots[best], 3, 0);
        }
        else
        {
            bool gold = Random.value < 0.10f;
            SetSlotKind(slots[best], gold ? 2 : 1, Random.Range(0, gemCols.Length));
        }
    }

    // local angle where the bottom strike lands (world contact dir = -90 deg)
    float ContactLocalAngle() { return Norm(-90f - logAngle); }

    // A bomb stays LIVE through the whole bottom strike window (flick while it's there = boom). Only once
    // it has fully ridden PAST the window untouched does it defuse — rewarding the dodge, keeping the ring
    // churning, and preventing bombs from piling up to the fill cap. (The gate is ignored: a defuse only
    // fires when the bomb has already left the window, so it can never rob an in-flight knife of a hit.)
    void CheckBombPasses(bool unused)
    {
        float contact = ContactLocalAngle();
        for (int i = 0; i < SLOTS; i++)
        {
            var s = slots[i];
            if (s.kind != 3) { s.inStrike = false; continue; }
            float d = Mathf.Abs(Mathf.DeltaAngle(contact, s.ang));   // distance from bottom
            if (d < GOOD_WIN) s.inStrike = true;                     // armed: now in the danger window
            else if (s.inStrike && d > 34f)                          // rode fully past the window untouched
            {
                s.inStrike = false;
                s.passCount++;
                if (s.passCount >= 2)                                // survived two dodges -> finally defuse
                {
                    Vector3 wp = s.root.position;
                    SetSlotKind(s, 0, 0);
                    Juice.Blip(300f, 0.06f, 0.16f);
                    Juice.Pop(wp, new Color(0.55f, 0.6f, 0.68f), 5);
                }
            }
        }
    }

    void Resolve()
    {
        float contact = ContactLocalAngle();
        float win = fever ? GOOD_WIN + 3.5f : GOOD_WIN;

        // DANGER FIRST: a bomb anywhere inside the strike window detonates — even if a fruit sits beside it.
        // This is the whole go/no-go: you must hold your flick while a bomb rides through the window.
        int bombHit = -1; float bombErr = 999f;
        for (int i = 0; i < SLOTS; i++)
        {
            if (slots[i].kind != 3) continue;
            float e = AngDiff(slots[i].ang, contact);
            if (e < bombErr) { bombErr = e; bombHit = i; }
        }
        if (bombHit >= 0 && bombErr <= win) { Detonate(slots[bombHit].root.position); return; }

        // otherwise slice the nearest fruit/gold in the window
        int hit = -1; float hitErr = 999f;
        for (int i = 0; i < SLOTS; i++)
        {
            if (slots[i].kind != 1 && slots[i].kind != 2) continue;
            float e = AngDiff(slots[i].ang, contact);
            if (e < hitErr) { hitErr = e; hit = i; }
        }

        if (hit < 0 || hitErr > win)
        {
            Whiff();
            return;
        }

        var s = slots[hit];
        Vector3 wp = s.root.position;

        // SLICE!
        bool gold = s.kind == 2;
        bool perfect = hitErr <= PERFECT_WIN;
        Color col = gold ? new Color(1f, 0.82f, 0.25f) : gemCols[s.colorIdx];
        SpawnHalves(wp, col, gold);
        SetSlotKind(s, 0, 0);

        combo++;
        if (combo > bestCombo) { bestCombo = combo; PlayerPrefs.SetInt("orbitslice_bestcombo", bestCombo); }
        int basePts = gold ? 50 : 10;
        if (perfect) basePts += gold ? 30 : 12;
        int mult = 1 + Mathf.Min(combo, 10) / 2;   // combo multiplier ramp
        if (fever) mult *= 2;
        int gain = basePts * mult;
        score += gain;
        if (score > best) { best = score; PlayerPrefs.SetInt("orbitslice_best", best); }

        // pentatonic climb on clean combo
        int step = Mathf.Min(combo - 1, 12);
        float baseF = gold ? 700f : 540f;
        Juice.Blip(baseF * Mathf.Pow(1.05946f, PentaSemitone(step)), 0.075f, 0.4f);
        Juice.Score(wp);
        Juice.Pop(wp, col, gold ? 16 : 10);
        Juice.Shake(perfect ? 0.11f : 0.07f);

        lastGrade = perfect ? "PERFECT" : "SLICE";
        string big = (gold ? "GOLD! " : "") + (perfect ? "PERFECT " : "");
        comboText.text = portraitHud ? ("x" + combo + "  +" + gain) : (big + "x" + combo + "   +" + gain);
        comboFlash = 1f;

        if (!fever && combo >= FEVER_COMBO) StartFever();

        slicesThisLevel++;
        if (slicesThisLevel >= 8 + level * 2) LevelUp();

        RefreshHud();
        thr = Throw.Return;
    }

    void Whiff()
    {
        combo = 0;
        if (fever) EndFever();
        whiffFlash = 1f;
        comboText.text = "MISS";
        comboFlash = 0.6f;
        lastGrade = "WHIFF";
        Juice.Blip(150f, 0.10f, 0.32f);
        Juice.Shake(0.06f);
        thr = Throw.Return;
        RefreshHud();
    }

    void Detonate(Vector3 wp)
    {
        if (state == State.Dead) return;
        state = State.Dead;
        deathTimer = 0f;
        if (fever) EndFever();
        combo = 0;
        Juice.Lose();
        Juice.Blip(70f, 0.3f, 0.55f);
        Juice.Pop(wp, new Color(1f, 0.5f, 0.15f), 20);
        Juice.Pop(wp, new Color(1f, 0.85f, 0.3f), 14);
        Juice.Shake(0.7f);
        if (score > best) best = score;
        PlayerPrefs.SetInt("orbitslice_best", Mathf.Max(best, PlayerPrefs.GetInt("orbitslice_best", 0)));
        PlayerPrefs.Save();
        Banner("BOOM!   GAME OVER\nLevel " + level + "    Score " + score + "\nTAP / R to retry", new Color(1f, 0.7f, 0.4f), 999f);
        comboText.text = "";
        hudScore.gameObject.SetActive(false);
        hudBest.gameObject.SetActive(false);
        hudLevel.gameObject.SetActive(false);
        feverText.text = "";
        flyKnifeT.gameObject.SetActive(false);
        launchGlowT.gameObject.SetActive(false);
    }

    void StartFever()
    {
        fever = true;
        Banner("FEVER!  SCORE x2", new Color(1f, 0.8f, 0.3f), 1.1f);
        feverText.text = "FEVER";
        Juice.Blip(880f, 0.1f, 0.4f); Juice.Blip(1180f, 0.12f, 0.42f);
    }
    void EndFever()
    {
        fever = false;
        feverText.text = "";
    }

    void LevelUp()
    {
        slicesThisLevel = 0;
        ApplyLevel(level + 1);
        Juice.Blip(660f, 0.1f, 0.4f); Juice.Blip(990f, 0.12f, 0.4f);
        Banner("LEVEL " + level, new Color(0.5f, 1f, 0.7f), 1.0f);
    }

    void TickDead(float dt, bool pressed)
    {
        deathTimer += dt;
        if (deathTimer > 0.45f && (Input.GetKeyDown(KeyCode.R) || pressed))
        {
            NewGame(false);
            attract = false;   // player retried — no demo
        }
        else if (deathTimer > 6f)
        {
            NewGame(true);
            attract = true;    // left idle on the game-over screen — resume the attract demo
        }
    }

    // ===================================================================== slice halves fx
    void SpawnHalves(Vector3 wp, Color col, bool gold)
    {
        for (int k = 0; k < 2; k++)
        {
            var h = halves[halfCursor % halves.Count]; halfCursor++;
            h.alive = true;
            h.t.gameObject.SetActive(true);
            h.t.position = wp;
            h.t.rotation = Random.rotation;
            h.t.localScale = new Vector3(0.24f, 0.30f, 0.16f) * (gold ? 1.25f : 1f);
            h.mr.sharedMaterial = gold ? goldMat : gemMats[Mathf.Clamp(System.Array.IndexOf(gemCols, col), 0, gemCols.Length - 1)];
            float dir = (k == 0) ? -1f : 1f;
            h.vel = new Vector3(dir * Random.Range(2.4f, 3.6f), Random.Range(2.2f, 3.8f), Random.Range(-1f, -2.4f));
            h.spin = new Vector3(Random.Range(-360f, 360f), Random.Range(-360f, 360f), Random.Range(-360f, 360f));
            h.life = 0.85f;
        }
    }

    void UpdateHalves(float dt)
    {
        for (int i = 0; i < halves.Count; i++)
        {
            var h = halves[i];
            if (!h.alive) continue;
            h.life -= dt;
            h.vel += Vector3.down * 11f * dt;
            h.t.position += h.vel * dt;
            h.t.Rotate(h.spin * dt, Space.Self);
            h.t.localScale *= (1f - dt * 0.6f);
            if (h.life <= 0f) { h.alive = false; h.t.gameObject.SetActive(false); }
        }
    }

    // ===================================================================== auto-demo brain
    float autoCooldown;
    bool AutoShouldFlick(float angVel)
    {
        autoCooldown -= Time.deltaTime;
        if (autoCooldown > 0f) return false;

        // predict the local contact angle at tip-reach (account for flight time)
        float flight = (STICK_Y - flyY) / FLY_SPEED;
        float predicted = Norm(-90f - (logAngle + angVel * flight));

        // find nearest FRUIT/GOLD to predicted; ensure no bomb is within the danger window
        int fruitHit = -1; float fruitErr = 999f, bombErr = 999f;
        for (int i = 0; i < SLOTS; i++)
        {
            if (slots[i].kind == 0) continue;
            float e = AngDiff(slots[i].ang, predicted);
            if (slots[i].kind == 3) bombErr = Mathf.Min(bombErr, e);
            else if (e < fruitErr) { fruitErr = e; fruitHit = i; }
        }
        // fire only if a fruit will be dead-centre and no bomb is anywhere near the strike (wide margin so
        // spin drift between predict and resolve can never drag a bomb into the now-lethal window)
        if (fruitHit >= 0 && fruitErr < 4.5f && bombErr > GOOD_WIN + 16f)
        {
            autoCooldown = Random.Range(0.16f, 0.34f);
            return true;
        }
        return false;
    }

    // ===================================================================== fever visual
    void ApplyFeverVisual()
    {
        // tint the hub + a gold bloom on the halo via emission strength; keep it subtle so neon survives
        if (hubMat != null && hubMat.HasProperty("_EmissionColor"))
        {
            Color baseC = new Color(0.30f, 0.85f, 0.95f);
            Color hot = new Color(1f, 0.78f, 0.30f);
            hubMat.SetColor("_EmissionColor", Color.Lerp(baseC, hot, feverTint) * (1.0f + feverTint * 0.6f));
        }
    }

    // ===================================================================== HUD
    TextMesh MakeText(float size, Color c, TextAnchor anchor)
    {
        var t = new GameObject("T").AddComponent<TextMesh>();
        t.fontSize = 96; t.characterSize = size; t.color = c; t.anchor = anchor;
        t.alignment = TextAlignment.Center;
        t.transform.SetParent(camT, false);
        t.transform.localRotation = Quaternion.identity;
        return t;
    }

    void BuildHud()
    {
        hudScore = MakeText(0.062f, new Color(1f, 0.95f, 0.7f), TextAnchor.UpperLeft);
        hudLevel = MakeText(0.050f, new Color(0.7f, 0.92f, 1f), TextAnchor.UpperLeft);
        hudBest = MakeText(0.050f, new Color(0.8f, 0.92f, 1f), TextAnchor.UpperRight);
        comboText = MakeText(0.072f, new Color(1f, 0.7f, 0.35f), TextAnchor.MiddleCenter);
        feverText = MakeText(0.070f, new Color(1f, 0.82f, 0.3f), TextAnchor.UpperCenter);
        bannerText = MakeText(0.10f, Color.white, TextAnchor.MiddleCenter);
        hintText = MakeText(0.046f, new Color(0.8f, 0.9f, 1f), TextAnchor.LowerCenter);
        dbg = MakeText(0.040f, new Color(0.6f, 1f, 0.7f), TextAnchor.LowerLeft);
        dbg.gameObject.SetActive(false);
        comboText.text = ""; bannerText.text = ""; feverText.text = "";
        hintText.text = "FLICK to slice  ·  dodge the bombs";

        // FEVER charge strip along the very top
        chargeBg = Prim(PrimitiveType.Quad, camT, new Vector3(0, 0, HUD_Z), new Vector3(4f, 0.12f, 1f), stripBg).transform;
        chargeFill = Prim(PrimitiveType.Quad, camT, new Vector3(0, 0, HUD_Z - 0.01f), new Vector3(0.01f, 0.12f, 1f), stripFill).transform;

        AdjustHud();
    }

    void AdjustHud()
    {
        if (camComp == null) return;
        float aspect = Mathf.Max(0.3f, camComp.aspect);
        halfH = HUD_Z * Mathf.Tan(camComp.fieldOfView * 0.5f * Mathf.Deg2Rad);
        halfW = halfH * aspect;
        const float REF_HALFW = 5.4f;
        hudScale = Mathf.Clamp(halfW / REF_HALFW, 0.5f, 1.3f);
        bool portrait = aspect < 0.85f;
        portraitHud = portrait;
        // in a narrow portrait the width is tiny — shrink all HUD text extra so the corner readouts don't collide
        hudPf = portrait ? 0.62f : 1f;
        float pf = hudPf;
        float ix = halfW * 0.94f, iy = halfH * 0.92f;

        float topStrip = iy + 0.30f * hudScale;
        hudScore.transform.localPosition = new Vector3(-ix, iy, HUD_Z); hudScore.characterSize = 0.062f * hudScale * pf;
        hudLevel.transform.localPosition = new Vector3(-ix, iy - 0.58f * hudScale * pf, HUD_Z); hudLevel.characterSize = 0.050f * hudScale * pf;
        hudBest.transform.localPosition = new Vector3(ix, iy, HUD_Z); hudBest.characterSize = 0.050f * hudScale * pf;
        feverText.transform.localPosition = new Vector3(0, iy - (portrait ? 0.52f : 0f) * hudScale, HUD_Z); feverText.characterSize = 0.060f * hudScale * pf;

        comboText.transform.localPosition = new Vector3(0, -halfH * 0.30f, HUD_Z);
        float cs = 0.072f * hudScale * pf;
        comboText.characterSize = (comboFlash <= 0f) ? cs : cs * (1f + Mathf.Max(0f, comboFlash) * 0.4f);

        hintText.transform.localPosition = new Vector3(0, -iy, HUD_Z); hintText.characterSize = 0.046f * hudScale * pf;
        dbg.transform.localPosition = new Vector3(-ix, -iy * 0.35f, HUD_Z); dbg.characterSize = 0.040f * hudScale;

        // charge strip geometry
        if (chargeBg)
        {
            float stripW = halfW * 1.86f;
            chargeBg.localPosition = new Vector3(0, topStrip, HUD_Z);
            chargeBg.localScale = new Vector3(stripW, 0.10f * hudScale, 1f);
            chargeFill.localPosition = new Vector3(0, topStrip, HUD_Z - 0.01f);
        }
    }

    void RefreshChargeStrip()
    {
        if (chargeFill == null || chargeBg == null) return;
        float frac = fever ? 1f : Mathf.Clamp01(combo / (float)FEVER_COMBO);
        float fullW = chargeBg.localScale.x;
        chargeFill.localScale = new Vector3(Mathf.Max(0.001f, fullW * frac), chargeBg.localScale.y, 1f);
        // left-anchor the fill
        chargeFill.localPosition = new Vector3(-fullW * 0.5f + fullW * frac * 0.5f, chargeBg.localPosition.y, HUD_Z - 0.01f);
        if (stripFill != null && stripFill.HasProperty("_EmissionColor"))
        {
            Color c = fever ? new Color(1f, 0.82f, 0.3f) : new Color(1f, 0.55f, 0.22f);
            stripFill.SetColor("_BaseColor", c);
            stripFill.SetColor("_EmissionColor", c * (fever ? 2.2f : 1.4f));
        }
    }

    void RefreshHud()
    {
        if (hudScore) hudScore.text = "SCORE " + score;
        // portrait is too narrow to fit COMBO on the LEVEL line without colliding with BEST — drop it there
        if (hudLevel) hudLevel.text = portraitHud ? ("LV " + level) : ("LEVEL " + level + (combo > 1 ? "   COMBO " + combo : ""));
        if (hudBest) hudBest.text = "BEST " + best + (bestCombo > 1 ? (portraitHud ? "\nx" + bestCombo : "\nMAX x" + bestCombo) : "");
    }

    // ===================================================================== banners
    void Banner(string s, Color c, float dur)
    {
        bannerText.transform.localPosition = new Vector3(0f, halfH * 0.42f, HUD_Z);
        bannerText.characterSize = 0.085f * hudScale * hudPf;
        bannerText.text = s; bannerText.color = c; bannerTimer = dur;
    }
    void TickBanner(float dt)
    {
        if (bannerTimer > 0f && bannerTimer < 900f)
        {
            bannerTimer -= dt;
            if (bannerTimer <= 0f) { bannerText.text = ""; bannerText.color = Color.white; }
        }
    }

    // ===================================================================== helpers
    static Vector3 LocalDir(float deg)
    {
        float r = deg * Mathf.Deg2Rad;
        return new Vector3(Mathf.Cos(r), Mathf.Sin(r), 0f);
    }
    static float Norm(float deg) { deg %= 360f; if (deg < 0f) deg += 360f; return deg; }
    static float AngDiff(float a, float b)
    {
        float d = Mathf.Abs(Norm(a) - Norm(b)) % 360f;
        return d > 180f ? 360f - d : d;
    }
    // pentatonic (major) scale semitone offsets, repeating up octaves
    static int PentaSemitone(int step)
    {
        int[] p = { 0, 2, 4, 7, 9 };
        return p[step % 5] + 12 * (step / 5);
    }

    void UpdateDbg(float angVel)
    {
        float contact = ContactLocalAngle();
        int filled = 0, bombs = 0;
        for (int i = 0; i < SLOTS; i++) { if (slots[i].kind != 0) filled++; if (slots[i].kind == 3) bombs++; }
        dbg.text = string.Format(
            "state {0}/{1} attract {2}\nlvl {3} spinBase {4:0} amp {5:0} dir {6:0}\nlogAng {7:0} angVel {8:0} contact {9:0.0}\nfilled {10} bombs {11} combo {12} fever {13}\nscore {14} grade {15} fps {16:0}",
            state, thr, attract, level, spinBase, spinAmp, spinDir,
            Norm(logAngle), angVel, contact, filled, bombs, combo, fever, score, lastGrade,
            1f / Mathf.Max(0.0001f, Time.smoothDeltaTime));
    }
}
