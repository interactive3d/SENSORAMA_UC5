using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;

/// <summary>
/// Step-based assembly / disassembly controller.
///
/// Step 0            = every part visible (fully assembled).
/// Step N (= StepCount) = every listed part hidden (fully disassembled).
/// Step k            = the first k steps are hidden, the rest are visible.
///
/// The order of the Parts list is the disassembly order. Parts flagged "Group With Previous"
/// are hidden/shown in the same step as the part above them.
///
/// No UI is included. Everything is controllable via the public API (SetStep, NextStep, ...),
/// and the methods are UnityEvent-friendly so they can later be wired to buttons, sliders or dropdowns.
/// </summary>
[DisallowMultipleComponent]
public class AssemblyStepController : MonoBehaviour
{
    // ------------------------------------------------------------------------------------------
    // Types
    // ------------------------------------------------------------------------------------------

    [Flags]
    public enum TransitionEffect
    {
        None = 0,
        Fade = 1 << 0,
        Scale = 1 << 1,
        Move = 1 << 2
    }

    public enum MoveDirectionMode
    {
        LocalAxis,      // Move Direction interpreted in the part's own axes
        WorldAxis,      // Move Direction interpreted in world axes
        AwayFromCenter  // Exploded view: away from the assembly center
    }

    public enum MultiStepMode
    {
        Simultaneous,   // Jumping several steps animates all affected parts at once
        Sequential      // Jumping several steps animates them one after another
    }

    [Serializable] public class IntEvent : UnityEvent<int> { }

    [Serializable]
    public class TransitionSettings
    {
        [Tooltip("Combination of effects used when hiding/showing. None = instant on/off.")]
        public TransitionEffect effects = TransitionEffect.Move | TransitionEffect.Fade;

        [Tooltip("Transition duration in seconds (0 = instant).")]
        [Min(0f)] public float duration = 0.6f;

        [Tooltip("Delay before the transition starts, in seconds.")]
        [Min(0f)] public float delay = 0f;

        [Tooltip("Easing curve (0..1 on both axes). Empty curve = linear.")]
        public AnimationCurve easing = AnimationCurve.EaseInOut(0f, 0f, 1f, 1f);

        [Header("Move")]
        public MoveDirectionMode moveMode = MoveDirectionMode.AwayFromCenter;

        [Tooltip("Direction for LocalAxis / WorldAxis. Also the fallback for AwayFromCenter.")]
        public Vector3 moveDirection = Vector3.up;

        [Tooltip("Move distance in world units.")]
        public float moveDistance = 0.5f;

        [Header("Scale")]
        [Tooltip("Scale multiplier when fully hidden (0 = shrink to nothing).")]
        [Min(0f)] public float hiddenScale = 0f;

        [Header("Fade")]
        [Tooltip("Optional transparent material used while fading (e.g. URP Lit with Surface Type = Transparent). " +
                 "The original texture and color are copied onto it. If empty, the part's own materials are faded, " +
                 "which only works if they are already transparent.")]
        public Material fadeMaterial;
    }

    [Serializable]
    public class AssemblyPart
    {
        [Tooltip("Display name (auto-filled from the target).")]
        public string label;

        [Tooltip("The Transform to hide/show.")]
        public Transform target;

        [Tooltip("Hide/show in the same step as the part above this one.")]
        public bool groupWithPrevious;

        [Tooltip("ON: the whole GameObject incl. children is faded and deactivated.\n" +
                 "OFF: only this object's own renderers/colliders are faded and disabled; children stay visible.\n" +
                 "Note: Move/Scale always carry children along (Unity hierarchy).")]
        public bool affectChildren = true;

        [Tooltip("Disable own colliders while hidden (used when Affect Children is OFF; " +
                 "otherwise the whole GameObject is deactivated anyway).")]
        public bool disableColliders = true;

        [Tooltip("Use the settings below instead of the controller's default transition.")]
        public bool useCustomSettings;

        public TransitionSettings customSettings = new TransitionSettings();

        public UnityEvent onHidden = new UnityEvent();
        public UnityEvent onShown = new UnityEvent();

        // --- Runtime state (not serialized) ---
        internal int step;
        internal float hiddenAmount;           // 0 = visible, 1 = hidden
        internal float animTarget;
        internal bool isAnimating;
        internal Coroutine routine;
        internal float currentAlpha = 1f;
        internal Vector3 originalLocalPosition;
        internal Vector3 hiddenLocalPosition;
        internal Vector3 originalLocalScale;
        internal Renderer[] renderers;
        internal Collider[] colliders;
        internal Material[][] originalMaterials;
        internal Material[][] fadeMaterials;
        internal Color[][] originalColors;
        internal bool fadeMaterialsApplied;
        internal bool blockApplied;

        /// <summary>Step this part belongs to (1-based). Valid after initialization.</summary>
        public int Step => step;

        /// <summary>0 = fully visible, 1 = fully hidden.</summary>
        public float HiddenAmount => hiddenAmount;
    }

    // ------------------------------------------------------------------------------------------
    // Inspector
    // ------------------------------------------------------------------------------------------

    [Header("Parts (list order = disassembly order)")]
    [SerializeField] private List<AssemblyPart> parts = new List<AssemblyPart>();

    [Tooltip("Root used by the 'Populate Parts From Children' context menu. Empty = this object.")]
    [SerializeField] private Transform partsRoot;

    [Header("Steps")]
    [Tooltip("Step applied instantly on Start.")]
    [SerializeField, Min(0)] private int initialStep = 0;

    [SerializeField] private MultiStepMode multiStepMode = MultiStepMode.Sequential;

    [Tooltip("Time offset between steps when Multi Step Mode = Sequential.")]
    [SerializeField, Min(0f)] private float sequentialInterval = 0.25f;

    [Tooltip("Global speed multiplier for all transitions (2 = twice as fast).")]
    [SerializeField, Min(0.01f)] private float speedMultiplier = 1f;

    [SerializeField] private bool useUnscaledTime = false;

    [Header("Default Transition")]
    [SerializeField] private TransitionSettings defaultSettings = new TransitionSettings();

    [Tooltip("Center for AwayFromCenter movement. Empty = bounds center of all parts.")]
    [SerializeField] private Transform explosionCenter;

    [Tooltip("Shader color property to fade/tint. Empty = auto (_BaseColor for URP/HDRP, _Color for Built-in).")]
    [SerializeField] private string colorProperty = "";

    [Header("Highlight (next part to be removed)")]
    [SerializeField] private bool highlightNextStep = true;
    [SerializeField] private Color highlightColor = new Color(1f, 0.55f, 0f, 1f);
    [SerializeField, Range(0f, 1f)] private float highlightStrength = 0.5f;

    [Tooltip("Pulses per second. 0 = static highlight.")]
    [SerializeField, Min(0f)] private float highlightPulseSpeed = 1f;

    [Header("Events")]
    [Tooltip("Fired when the target step changes (argument = new step).")]
    public IntEvent onStepChanged = new IntEvent();

    [Tooltip("Fired when all transitions have finished (argument = current step).")]
    public IntEvent onTransitionCompleted = new IntEvent();

    // ------------------------------------------------------------------------------------------
    // Runtime
    // ------------------------------------------------------------------------------------------

    private readonly List<List<AssemblyPart>> groups = new List<List<AssemblyPart>>();
    private readonly List<Material> createdMaterials = new List<Material>();
    private MaterialPropertyBlock propertyBlock;
    private bool initialized;
    private bool isSettingStep;
    private int currentStep;
    private int activeTransitions;
    private int highlightedStep = -1;

    // ------------------------------------------------------------------------------------------
    // Public API
    // ------------------------------------------------------------------------------------------

    /// <summary>Highest step value (all parts hidden).</summary>
    public int StepCount { get { EnsureInitialized(); return groups.Count; } }

    /// <summary>Current target step.</summary>
    public int CurrentStep => currentStep;

    /// <summary>Current step as 0..1 (useful for progress bars).</summary>
    public float NormalizedStep => StepCount == 0 ? 0f : (float)currentStep / StepCount;

    /// <summary>True while any part is still animating.</summary>
    public bool IsAnimating => activeTransitions > 0;

    public bool IsFirstStep => currentStep == 0;
    public bool IsLastStep => currentStep >= StepCount;

    public IReadOnlyList<AssemblyPart> Parts => parts;

    public float SpeedMultiplier
    {
        get => speedMultiplier;
        set => speedMultiplier = Mathf.Max(0.01f, value);
    }

    public bool HighlightEnabled
    {
        get => highlightNextStep;
        set { highlightNextStep = value; highlightedStep = -1; }
    }

    public Color HighlightColor
    {
        get => highlightColor;
        set { highlightColor = value; highlightedStep = -1; }
    }

    /// <summary>Animate to the given step (clamped to 0..StepCount).</summary>
    public void SetStep(int step) => SetStep(step, false);

    /// <summary>Jump to the given step without animation.</summary>
    public void SetStepInstant(int step) => SetStep(step, true);

    /// <summary>Slider-friendly: rounds a float value to a step (use a slider 0..StepCount).</summary>
    public void SetStepFromFloat(float value) => SetStep(Mathf.RoundToInt(value));

    /// <summary>Slider-friendly: 0..1 mapped to 0..StepCount.</summary>
    public void SetStepNormalized(float normalized) => SetStep(Mathf.RoundToInt(Mathf.Clamp01(normalized) * StepCount));

    [ContextMenu("Next Step")]
    public void NextStep() => SetStep(currentStep + 1);

    [ContextMenu("Previous Step")]
    public void PreviousStep() => SetStep(currentStep - 1);

    [ContextMenu("Show All (Step 0)")]
    public void ShowAll() => SetStep(0);

    [ContextMenu("Hide All (Last Step)")]
    public void HideAll() => SetStep(StepCount);

    /// <summary>Dropdown-friendly: 0 = Simultaneous, 1 = Sequential.</summary>
    public void SetMultiStepMode(int mode) => multiStepMode = (MultiStepMode)Mathf.Clamp(mode, 0, 1);

    public void SetSpeedMultiplier(float value) => SpeedMultiplier = value;

    public void SetHighlightEnabled(bool enabled) => HighlightEnabled = enabled;

    /// <summary>Transforms that are hidden/shown in the given step (1-based).</summary>
    public List<Transform> GetPartsInStep(int step)
    {
        EnsureInitialized();
        var result = new List<Transform>();
        if (step < 1 || step > groups.Count) return result;
        foreach (AssemblyPart p in groups[step - 1]) result.Add(p.target);
        return result;
    }

    /// <summary>Label of the first part in the given step (handy for step captions in a future UI).</summary>
    public string GetStepLabel(int step)
    {
        EnsureInitialized();
        if (step < 1 || step > groups.Count) return string.Empty;
        return groups[step - 1][0].label;
    }

    public void SetStep(int step, bool instant)
    {
        EnsureInitialized();
        step = Mathf.Clamp(step, 0, groups.Count);

        int previous = currentStep;
        currentStep = step;
        bool forward = step >= previous;

        // Collect the steps whose parts need to change, ordered in the direction of travel.
        var changing = new List<int>();
        for (int g = 1; g <= groups.Count; g++)
        {
            float target = g <= step ? 1f : 0f;
            if (GroupNeedsChange(g, target)) changing.Add(g);
        }
        if (!forward) changing.Reverse();

        isSettingStep = true;
        for (int k = 0; k < changing.Count; k++)
        {
            int g = changing[k];
            float target = g <= step ? 1f : 0f;
            float extraDelay = multiStepMode == MultiStepMode.Sequential ? k * sequentialInterval : 0f;
            foreach (AssemblyPart p in groups[g - 1])
                StartTransition(p, target, instant, extraDelay);
        }
        isSettingStep = false;

        highlightedStep = -1; // force highlight refresh

        if (previous != step) onStepChanged.Invoke(step);
        if (activeTransitions == 0) onTransitionCompleted.Invoke(step);
    }

    /// <summary>
    /// Restores everything to the assembled state and re-captures parts and settings.
    /// Call after changing the Parts list or Move settings at runtime.
    /// </summary>
    public void Reinitialize()
    {
        int keepStep = currentStep;

        if (initialized)
        {
            foreach (AssemblyPart p in AllInitializedParts())
            {
                CancelTransition(p);
                RestorePart(p);
            }
        }

        DestroyCreatedMaterials();
        activeTransitions = 0;
        currentStep = 0;
        initialized = false;

        Initialize();
        SetStep(keepStep, true);
    }

    // ------------------------------------------------------------------------------------------
    // Unity lifecycle
    // ------------------------------------------------------------------------------------------

    private void Awake() => EnsureInitialized();

    private void Start() => SetStep(initialStep, true);

    private void Update()
    {
        if (!initialized) return;

        int target = highlightNextStep && currentStep < groups.Count ? currentStep + 1 : 0;
        if (target != highlightedStep)
        {
            int old = highlightedStep;
            highlightedStep = target;
            RefreshGroupMaterials(old);
            RefreshGroupMaterials(target);
        }
        else if (target > 0 && highlightPulseSpeed > 0f)
        {
            RefreshGroupMaterials(target);
        }
    }

    private void OnDisable()
    {
        // Snap any running transition to its end state so nothing is left half-way.
        if (!initialized) return;
        foreach (AssemblyPart p in AllInitializedParts())
        {
            if (!p.isAnimating || p.target == null) continue;
            float target = p.animTarget;
            CancelTransition(p);
            p.hiddenAmount = target;
            ApplyState(p);
        }
        activeTransitions = 0;
    }

    private void OnDestroy()
    {
        if (initialized)
        {
            foreach (AssemblyPart p in AllInitializedParts())
                if (p.fadeMaterialsApplied) RestoreOriginalMaterials(p);
        }
        DestroyCreatedMaterials();
    }

    private void OnValidate()
    {
        foreach (AssemblyPart p in parts)
        {
            if (p != null && p.target != null && string.IsNullOrEmpty(p.label))
                p.label = p.target.name;
        }
    }

    // ------------------------------------------------------------------------------------------
    // Editor helpers (right-click the component header)
    // ------------------------------------------------------------------------------------------

    [ContextMenu("Populate Parts From Children")]
    private void PopulatePartsFromChildren()
    {
        Transform root = partsRoot != null ? partsRoot : transform;
#if UNITY_EDITOR
        UnityEditor.Undo.RecordObject(this, "Populate Assembly Parts");
#endif
        var existing = new HashSet<Transform>();
        foreach (AssemblyPart p in parts)
            if (p != null && p.target != null) existing.Add(p.target);

        foreach (Transform child in root)
        {
            if (existing.Contains(child)) continue;
            parts.Add(new AssemblyPart { label = child.name, target = child });
        }
#if UNITY_EDITOR
        UnityEditor.EditorUtility.SetDirty(this);
#endif
    }

    [ContextMenu("Reverse Parts Order")]
    private void ReversePartsOrder()
    {
#if UNITY_EDITOR
        UnityEditor.Undo.RecordObject(this, "Reverse Assembly Parts");
#endif
        parts.Reverse();
#if UNITY_EDITOR
        UnityEditor.EditorUtility.SetDirty(this);
#endif
    }

    // ------------------------------------------------------------------------------------------
    // Initialization
    // ------------------------------------------------------------------------------------------

    private void EnsureInitialized()
    {
        if (!initialized) Initialize();
    }

    private void Initialize()
    {
        propertyBlock = new MaterialPropertyBlock();
        groups.Clear();

        for (int i = 0; i < parts.Count; i++)
        {
            AssemblyPart p = parts[i];
            if (p == null || p.target == null)
            {
                Debug.LogWarning($"[AssemblyStepController] Part #{i} has no target and is skipped.", this);
                continue;
            }

            if (p.affectChildren && transform.IsChildOf(p.target))
            {
                Debug.LogWarning($"[AssemblyStepController] '{p.target.name}' contains this controller. " +
                                 "Deactivating it would stop the controller — move the controller elsewhere.", this);
            }

            if (!p.groupWithPrevious || groups.Count == 0)
                groups.Add(new List<AssemblyPart>());

            groups[groups.Count - 1].Add(p);
            p.step = groups.Count;
        }

        // Capture renderers first (needed for bounds), then everything else.
        foreach (AssemblyPart p in AllPartsInGroups()) CaptureRenderers(p);

        Vector3 center = explosionCenter != null ? explosionCenter.position : ComputeAssemblyCenter();
        foreach (AssemblyPart p in AllPartsInGroups()) CaptureState(p, center);

        initialized = true;
    }

    private void CaptureRenderers(AssemblyPart p)
    {
        p.renderers = p.affectChildren
            ? p.target.GetComponentsInChildren<Renderer>(true)
            : p.target.GetComponents<Renderer>();

        p.colliders = p.affectChildren
            ? p.target.GetComponentsInChildren<Collider>(true)
            : p.target.GetComponents<Collider>();
    }

    private void CaptureState(AssemblyPart p, Vector3 center)
    {
        Transform tr = p.target;
        TransitionSettings s = GetSettings(p);

        p.hiddenAmount = 0f;
        p.isAnimating = false;
        p.routine = null;
        p.currentAlpha = 1f;
        p.fadeMaterials = null;
        p.fadeMaterialsApplied = false;
        p.blockApplied = false;

        p.originalLocalPosition = tr.localPosition;
        p.originalLocalScale = tr.localScale;

        Vector3 hiddenWorld = tr.position + ComputeWorldOffset(p, s, center);
        p.hiddenLocalPosition = tr.parent != null ? tr.parent.InverseTransformPoint(hiddenWorld) : hiddenWorld;

        p.originalMaterials = new Material[p.renderers.Length][];
        p.originalColors = new Color[p.renderers.Length][];
        for (int i = 0; i < p.renderers.Length; i++)
        {
            Material[] mats = p.renderers[i].sharedMaterials;
            p.originalMaterials[i] = mats;
            p.originalColors[i] = new Color[mats.Length];
            for (int m = 0; m < mats.Length; m++)
            {
                string prop = ResolveColorProperty(mats[m]);
                p.originalColors[i][m] = prop != null ? mats[m].GetColor(prop) : Color.white;
            }
        }
    }

    private Vector3 ComputeWorldOffset(AssemblyPart p, TransitionSettings s, Vector3 center)
    {
        Vector3 dir;
        switch (s.moveMode)
        {
            case MoveDirectionMode.LocalAxis:
                dir = p.target.TransformDirection(s.moveDirection);
                break;
            case MoveDirectionMode.WorldAxis:
                dir = s.moveDirection;
                break;
            default:
                dir = GetPartCenter(p) - center;
                if (dir.sqrMagnitude < 1e-6f) dir = s.moveDirection;
                break;
        }
        return dir.sqrMagnitude > 1e-8f ? dir.normalized * s.moveDistance : Vector3.zero;
    }

    private Vector3 ComputeAssemblyCenter()
    {
        bool hasBounds = false;
        Bounds b = default;
        foreach (AssemblyPart p in AllPartsInGroups())
        {
            foreach (Renderer r in p.renderers)
            {
                if (r == null) continue;
                if (!hasBounds) { b = r.bounds; hasBounds = true; }
                else b.Encapsulate(r.bounds);
            }
        }
        return hasBounds ? b.center : transform.position;
    }

    private static Vector3 GetPartCenter(AssemblyPart p)
    {
        bool hasBounds = false;
        Bounds b = default;
        foreach (Renderer r in p.renderers)
        {
            if (r == null) continue;
            if (!hasBounds) { b = r.bounds; hasBounds = true; }
            else b.Encapsulate(r.bounds);
        }
        return hasBounds ? b.center : p.target.position;
    }

    // ------------------------------------------------------------------------------------------
    // Transitions
    // ------------------------------------------------------------------------------------------

    private bool GroupNeedsChange(int group, float target)
    {
        foreach (AssemblyPart p in groups[group - 1])
        {
            bool needs = p.isAnimating ? p.animTarget != target : p.hiddenAmount != target;
            if (needs) return true;
        }
        return false;
    }

    private void StartTransition(AssemblyPart p, float target, bool instant, float extraDelay)
    {
        CancelTransition(p);

        if (instant || !isActiveAndEnabled)
        {
            float start = p.hiddenAmount;
            p.hiddenAmount = target;
            ApplyState(p);
            if (start != target) (target >= 1f ? p.onHidden : p.onShown).Invoke();
            return;
        }

        p.isAnimating = true;
        p.animTarget = target;
        activeTransitions++;

        Coroutine c = StartCoroutine(TransitionRoutine(p, target, extraDelay));
        if (p.isAnimating) p.routine = c; // it may already have finished synchronously
    }

    private IEnumerator TransitionRoutine(AssemblyPart p, float target, float extraDelay)
    {
        TransitionSettings s = GetSettings(p);
        float speed = Mathf.Max(0.01f, speedMultiplier);

        float delay = (s.delay + extraDelay) / speed;
        if (delay > 0f)
        {
            if (useUnscaledTime) yield return new WaitForSecondsRealtime(delay);
            else yield return new WaitForSeconds(delay);
        }

        float startAmount = p.hiddenAmount;
        float duration = s.duration / speed;

        if (duration > 0f)
        {
            while (p.hiddenAmount != target)
            {
                yield return null;
                if (p.target == null) yield break;
                p.hiddenAmount = Mathf.MoveTowards(p.hiddenAmount, target, DeltaTime / duration);
                if (p.hiddenAmount != target) ApplyState(p);
            }
        }

        CompleteTransition(p, target, startAmount);
    }

    private void CompleteTransition(AssemblyPart p, float target, float startAmount)
    {
        p.hiddenAmount = target;
        p.routine = null;
        if (p.isAnimating)
        {
            p.isAnimating = false;
            activeTransitions = Mathf.Max(0, activeTransitions - 1);
        }

        ApplyState(p);

        if (startAmount != target) (target >= 1f ? p.onHidden : p.onShown).Invoke();
        if (activeTransitions == 0 && !isSettingStep) onTransitionCompleted.Invoke(currentStep);
    }

    private void CancelTransition(AssemblyPart p)
    {
        if (p.routine != null)
        {
            StopCoroutine(p.routine);
            p.routine = null;
        }
        if (p.isAnimating)
        {
            p.isAnimating = false;
            activeTransitions = Mathf.Max(0, activeTransitions - 1);
        }
    }

    // ------------------------------------------------------------------------------------------
    // Applying visual state
    // ------------------------------------------------------------------------------------------

    private void ApplyState(AssemblyPart p)
    {
        if (p.target == null) return;

        TransitionSettings s = GetSettings(p);
        float t = Evaluate(s, p.hiddenAmount);
        Transform tr = p.target;

        if (Has(s.effects, TransitionEffect.Move))
            tr.localPosition = Vector3.LerpUnclamped(p.originalLocalPosition, p.hiddenLocalPosition, t);

        if (Has(s.effects, TransitionEffect.Scale))
            tr.localScale = p.originalLocalScale * Mathf.LerpUnclamped(1f, s.hiddenScale, t);

        SetVisible(p, p.hiddenAmount < 1f);

        float alpha = Has(s.effects, TransitionEffect.Fade) ? 1f - t : 1f;
        UpdateMaterials(p, alpha);
    }

    private void RestorePart(AssemblyPart p)
    {
        if (p.target == null) return;
        p.target.localPosition = p.originalLocalPosition;
        p.target.localScale = p.originalLocalScale;
        p.hiddenAmount = 0f;
        SetVisible(p, true);
        if (p.fadeMaterialsApplied) RestoreOriginalMaterials(p);
        ClearPropertyBlocks(p);
    }

    private static void SetVisible(AssemblyPart p, bool visible)
    {
        if (p.affectChildren)
        {
            GameObject go = p.target.gameObject;
            if (go.activeSelf != visible) go.SetActive(visible);
            return;
        }

        foreach (Renderer r in p.renderers)
            if (r != null) r.enabled = visible;

        if (p.disableColliders)
            foreach (Collider c in p.colliders)
                if (c != null) c.enabled = visible;
    }

    private void UpdateMaterials(AssemblyPart p, float alpha)
    {
        p.currentAlpha = alpha;
        TransitionSettings s = GetSettings(p);
        bool fading = alpha < 0.999f;

        if (fading && s.fadeMaterial != null && !p.fadeMaterialsApplied) ApplyFadeMaterials(p, s.fadeMaterial);
        else if (!fading && p.fadeMaterialsApplied) RestoreOriginalMaterials(p);

        float highlight = GetHighlight(p);
        bool needsBlock = fading || highlight > 0.001f;

        if (!needsBlock)
        {
            if (p.blockApplied) ClearPropertyBlocks(p);
            return;
        }

        for (int i = 0; i < p.renderers.Length; i++)
        {
            Renderer r = p.renderers[i];
            if (r == null) continue;

            Material[] mats = r.sharedMaterials;
            for (int m = 0; m < mats.Length; m++)
            {
                string prop = ResolveColorProperty(mats[m]);
                if (prop == null) continue;

                Color baseColor = m < p.originalColors[i].Length ? p.originalColors[i][m] : Color.white;
                Color c = Color.Lerp(baseColor, highlightColor, highlight);
                c.a = baseColor.a * alpha;

                propertyBlock.Clear();
                propertyBlock.SetColor(prop, c);
                r.SetPropertyBlock(propertyBlock, m);
            }
        }
        p.blockApplied = true;
    }

    private void ClearPropertyBlocks(AssemblyPart p)
    {
        foreach (Renderer r in p.renderers)
        {
            if (r == null) continue;
            int count = r.sharedMaterials.Length;
            for (int m = 0; m < count; m++) r.SetPropertyBlock(null, m);
        }
        p.blockApplied = false;
    }

    private void ApplyFadeMaterials(AssemblyPart p, Material template)
    {
        if (p.fadeMaterials == null)
        {
            p.fadeMaterials = new Material[p.renderers.Length][];
            for (int i = 0; i < p.renderers.Length; i++)
            {
                Material[] originals = p.originalMaterials[i];
                var instances = new Material[originals.Length];
                for (int m = 0; m < originals.Length; m++)
                {
                    var inst = new Material(template) { name = template.name + " (Fade)" };
                    CopyMainTexture(originals[m], inst);
                    instances[m] = inst;
                    createdMaterials.Add(inst);
                }
                p.fadeMaterials[i] = instances;
            }
        }

        for (int i = 0; i < p.renderers.Length; i++)
            if (p.renderers[i] != null) p.renderers[i].sharedMaterials = p.fadeMaterials[i];

        p.fadeMaterialsApplied = true;
    }

    private static void RestoreOriginalMaterials(AssemblyPart p)
    {
        for (int i = 0; i < p.renderers.Length; i++)
            if (p.renderers[i] != null) p.renderers[i].sharedMaterials = p.originalMaterials[i];

        p.fadeMaterialsApplied = false;
    }

    private static void CopyMainTexture(Material from, Material to)
    {
        if (from == null || to == null) return;
        string src = GetMainTextureProperty(from);
        string dst = GetMainTextureProperty(to);
        if (src == null || dst == null) return;

        to.SetTexture(dst, from.GetTexture(src));
        to.SetTextureScale(dst, from.GetTextureScale(src));
        to.SetTextureOffset(dst, from.GetTextureOffset(src));
    }

    private static string GetMainTextureProperty(Material mat)
    {
        if (mat.HasProperty("_BaseMap")) return "_BaseMap";
        if (mat.HasProperty("_MainTex")) return "_MainTex";
        return null;
    }

    private string ResolveColorProperty(Material mat)
    {
        if (mat == null) return null;
        if (!string.IsNullOrEmpty(colorProperty) && mat.HasProperty(colorProperty)) return colorProperty;
        if (mat.HasProperty("_BaseColor")) return "_BaseColor";
        if (mat.HasProperty("_Color")) return "_Color";
        return null;
    }

    // ------------------------------------------------------------------------------------------
    // Highlight
    // ------------------------------------------------------------------------------------------

    private float GetHighlight(AssemblyPart p)
    {
        if (!highlightNextStep || p.isAnimating || p.hiddenAmount > 0f || p.step != highlightedStep)
            return 0f;

        float pulse = 1f;
        if (highlightPulseSpeed > 0f)
            pulse = 0.35f + 0.65f * (0.5f + 0.5f * Mathf.Sin(CurrentTime * highlightPulseSpeed * Mathf.PI * 2f));

        return highlightStrength * pulse;
    }

    private void RefreshGroupMaterials(int step)
    {
        if (step < 1 || step > groups.Count) return;
        foreach (AssemblyPart p in groups[step - 1])
            if (!p.isAnimating && p.target != null) UpdateMaterials(p, p.currentAlpha);
    }

    // ------------------------------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------------------------------

    private TransitionSettings GetSettings(AssemblyPart p) =>
        p.useCustomSettings && p.customSettings != null ? p.customSettings : defaultSettings;

    private static float Evaluate(TransitionSettings s, float amount) =>
        s.easing != null && s.easing.length > 0 ? s.easing.Evaluate(amount) : amount;

    private static bool Has(TransitionEffect value, TransitionEffect flag) => (value & flag) != 0;

    private float DeltaTime => useUnscaledTime ? Time.unscaledDeltaTime : Time.deltaTime;

    private float CurrentTime => useUnscaledTime ? Time.unscaledTime : Time.time;

    private IEnumerable<AssemblyPart> AllPartsInGroups()
    {
        foreach (List<AssemblyPart> g in groups)
            foreach (AssemblyPart p in g)
                yield return p;
    }

    private IEnumerable<AssemblyPart> AllInitializedParts() => AllPartsInGroups();

    private void DestroyCreatedMaterials()
    {
        foreach (Material m in createdMaterials)
        {
            if (m == null) continue;
            if (Application.isPlaying) Destroy(m);
            else DestroyImmediate(m);
        }
        createdMaterials.Clear();
    }
}
