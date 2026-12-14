#if UNITY_EDITOR
using UnityEditor;
using UnityEngine;

/// <summary>
/// Adds a "Step Control" panel (First / Previous / Next / Last buttons, step slider, progress)
/// on top of the AssemblyStepController inspector.
/// Place this file in any folder named "Editor" (e.g. Assets/Editor/).
/// </summary>
[CustomEditor(typeof(AssemblyStepController))]
public class AssemblyStepControllerEditor : Editor
{
    private const string InstantPrefKey = "AssemblyStepController.InstantSteps";

    public override bool RequiresConstantRepaint() => Application.isPlaying;

    public override void OnInspectorGUI()
    {
        var controller = (AssemblyStepController)target;

        DrawStepControls(controller);
        EditorGUILayout.Space(8);
        DrawDefaultInspector();
    }

    private void DrawStepControls(AssemblyStepController c)
    {
        EditorGUILayout.LabelField("Step Control", EditorStyles.boldLabel);

        using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
        {
            if (!Application.isPlaying)
            {
                EditorGUILayout.HelpBox(
                    "Enter Play Mode to step through the assembly.\n" +
                    "(Stepping in Edit Mode would permanently move/hide the parts in your scene.)",
                    MessageType.Info);
                return;
            }

            int count = c.StepCount;
            if (count == 0)
            {
                EditorGUILayout.HelpBox("No parts assigned. Add parts to the list below.", MessageType.Warning);
                return;
            }

            int current = c.CurrentStep;

            // --- Progress bar ---
            string status = current == 0
                ? $"Step 0 / {count}  –  Assembled"
                : current == count
                    ? $"Step {count} / {count}  –  Fully disassembled"
                    : $"Step {current} / {count}  –  Removed: {c.GetStepLabel(current)}";

            if (c.IsAnimating) status += "  (animating…)";

            Rect barRect = GUILayoutUtility.GetRect(18, 20, GUILayout.ExpandWidth(true));
            EditorGUI.ProgressBar(barRect, (float)current / count, status);

            EditorGUILayout.Space(4);

            // --- Buttons ---
            bool instant = EditorPrefs.GetBool(InstantPrefKey, false);

            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(c.IsFirstStep))
                {
                    if (GUILayout.Button("« First", GUILayout.Height(28)))
                        c.SetStep(0, instant);

                    if (GUILayout.Button("‹ Previous", GUILayout.Height(28)))
                        c.SetStep(current - 1, instant);
                }

                using (new EditorGUI.DisabledScope(c.IsLastStep))
                {
                    if (GUILayout.Button("Next ›", GUILayout.Height(28)))
                        c.SetStep(current + 1, instant);

                    if (GUILayout.Button("Last »", GUILayout.Height(28)))
                        c.SetStep(count, instant);
                }
            }

            // --- Slider ---
            EditorGUI.BeginChangeCheck();
            int sliderStep = EditorGUILayout.IntSlider("Go To Step", current, 0, count);
            if (EditorGUI.EndChangeCheck())
                c.SetStep(sliderStep, instant);

            // --- Options ---
            EditorGUI.BeginChangeCheck();
            instant = EditorGUILayout.Toggle(new GUIContent("Instant (no animation)",
                "Jump between steps without playing transitions."), instant);
            if (EditorGUI.EndChangeCheck())
                EditorPrefs.SetBool(InstantPrefKey, instant);

            // --- Next part preview ---
            if (!c.IsLastStep)
            {
                EditorGUILayout.LabelField("Next to remove", c.GetStepLabel(current + 1), EditorStyles.miniLabel);
            }
        }
    }
}
#endif
