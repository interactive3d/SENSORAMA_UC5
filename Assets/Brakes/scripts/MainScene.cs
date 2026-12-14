using UnityEngine;

/// <summary>
/// Rotates a selected object around a chosen axis at a configurable speed.
/// Attach to any GameObject (e.g. an empty "Controllers" object) and assign the target in the Inspector.
/// If no target is assigned, the object this script is attached to is rotated.
/// </summary>
public class MainScene : MonoBehaviour
{
    public enum RotationAxis
    {
        X,
        Y,
        Z,
        Custom
    }

    [Header("Target")]
    [Tooltip("Object to rotate. Leave empty to rotate this GameObject.")]
    [SerializeField] private Transform target;

    [Header("Rotation")]
    [Tooltip("Rotation speed in degrees per second. Negative values reverse the direction.")]
    [SerializeField] private float speed = 45f;

    [Tooltip("Axis to rotate around.")]
    [SerializeField] private RotationAxis axis = RotationAxis.Y;

    [Tooltip("Used only when Axis is set to Custom.")]
    [SerializeField] private Vector3 customAxis = new Vector3(1f, 1f, 0f);

    [Tooltip("Self = the object's local axes, World = global scene axes.")]
    [SerializeField] private Space rotationSpace = Space.Self;

    [Tooltip("Enable or pause the rotation.")]
    [SerializeField] private bool isRotating = true;

    private void Awake()
    {
        if (target == null)
        {
            target = transform;
        }
    }

    private void Update()
    {
        if (!isRotating || target == null)
        {
            return;
        }

        Vector3 axisVector = GetAxisVector();
        if (axisVector == Vector3.zero)
        {
            return;
        }

        target.Rotate(axisVector, speed * Time.deltaTime, rotationSpace);
    }

    private Vector3 GetAxisVector()
    {
        switch (axis)
        {
            case RotationAxis.X: return Vector3.right;
            case RotationAxis.Y: return Vector3.up;
            case RotationAxis.Z: return Vector3.forward;
            case RotationAxis.Custom: return customAxis.normalized;
            default: return Vector3.up;
        }
    }

    // --- Public API (usable from UI buttons, sliders, other scripts or UnityEvents) ---

    public void SetTarget(Transform newTarget) => target = newTarget != null ? newTarget : transform;

    public void SetSpeed(float newSpeed) => speed = newSpeed;

    /// <summary>0 = X, 1 = Y, 2 = Z, 3 = Custom. Handy for a UI Dropdown's OnValueChanged.</summary>
    public void SetAxis(int axisIndex) => axis = (RotationAxis)Mathf.Clamp(axisIndex, 0, 3);

    public void SetAxis(RotationAxis newAxis) => axis = newAxis;

    public void SetCustomAxis(Vector3 newAxis) => customAxis = newAxis;

    public void SetRotating(bool rotating) => isRotating = rotating;

    public void ToggleRotation() => isRotating = !isRotating;

    public void ReverseDirection() => speed = -speed;
}