using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Draws the A* path as a dotted line made of real GameObjects, so it is visible
/// in the running game (Gizmos only show in the editor).
///
/// SETUP
///  1. Attach to any GameObject and assign the Pathfinder (your AStarPathfinder).
///  2. Optional: assign a Dot Prefab (a small mesh with NO collider works best).
///     If empty, small spheres are created for you (assign a Dot Material to color them).
///  3. To sit the dots on the terrain: set Ground Mask to your terrain's layer.
///     The terrain needs a collider (Terrain Collider or Mesh Collider) for the raycasts.
///     With no Ground Mask the dots hover at Grid Plane Y + Hover Offset instead.
///
/// Press the jump action (Space): the path is recalculated and the dots appear.
/// Dots are pooled, so repeated presses do not keep creating new objects.
/// </summary>
public class PathDotRenderer : MonoBehaviour
{
    [Header("References")]
    public AStarPathfinder pathfinder;

    [Header("Dots")]
    [Tooltip("Optional. Leave empty to use small spheres.")]
    public GameObject dotPrefab;
    [Tooltip("Only used for the fallback spheres.")]
    public Material dotMaterial;
    [Tooltip("Only used for the fallback spheres (diameter, metres).")]
    public float dotSize = 0.15f;
    [Tooltip("Distance between dots along the path, in metres.")]
    public float dotSpacing = 0.5f;
    [Tooltip("Safety cap on how many dots a path can create.")]
    public int maxDots = 400;

    [Header("Placement")]
    [Tooltip("Raycast down onto the terrain so dots follow its surface.")]
    public bool snapToGround = true;
    [Tooltip("Layer(s) of the terrain mesh. Empty = no snapping (dots hover at the grid plane).")]
    public LayerMask groundMask;
    [Tooltip("How far above the surface (or grid plane) the dots float, in metres.")]
    public float hoverOffset = 0.1f;
    [Tooltip("The ground raycast starts this far above the path point.")]
    public float rayStartHeight = 50f;
    public float rayMaxDistance = 200f;
    [Tooltip("Tilt dots to match the slope (useful for flat discs).")]
    public bool alignToSurface = false;

    [Header("Behaviour")]
    [Tooltip("After the first press, rebuild the dots whenever the pathfinder produces a new path.")]
    public bool keepUpdated = false;

    private InputAction showAction;
    private Transform container;
    private readonly List<GameObject> dots = new List<GameObject>();
    private readonly List<Vector3> positions = new List<Vector3>();
    private IReadOnlyList<Vector3> lastPath;
    private bool visible;
    private bool warnedMask;

    // ------------------------------------------------------------------
    // Unity lifecycle
    // ------------------------------------------------------------------
    private void Awake()
    {
        // Root-level container so a scaled/rotated parent can't distort the dots.
        container = new GameObject("PathDots").transform;
    }

    private void OnEnable()
    {
        showAction = new InputAction("showPath", InputActionType.Button, "<Keyboard>/space");
        showAction.Enable();
    }

    private void OnDisable()
    {
        showAction?.Dispose();
        showAction = null;
    }

    private void OnDestroy()
    {
        if (container != null) Destroy(container.gameObject);
    }

    private void Update()
    {
        if (pathfinder == null) return;

        if (showAction != null && showAction.WasPressedThisFrame())
        {
            ShowPath();
        }
        else if (visible && keepUpdated && !ReferenceEquals(pathfinder.Path, lastPath))
        {
            // The pathfinder builds a brand-new list on every recalculation,
            // so a changed reference means a new path is available.
            Rebuild();
        }
    }

    // ------------------------------------------------------------------
    // Public API
    // ------------------------------------------------------------------
    /// <summary>Recalculate the path and show it as dots.</summary>
    public void ShowPath()
    {
        pathfinder.RecalculatePath(); // make sure we draw a fresh path, not a stale one
        visible = true;
        Rebuild();
    }

    /// <summary>Hide all dots (they stay pooled for reuse).</summary>
    public void Hide()
    {
        visible = false;
        SetActiveCount(0);
    }

    // ------------------------------------------------------------------
    // Building the dotted line
    // ------------------------------------------------------------------
    private void Rebuild()
    {
        IReadOnlyList<Vector3> path = pathfinder.Path;
        lastPath = path;

        BuildPositions(path);

        if (snapToGround && groundMask.value == 0 && !warnedMask)
        {
            Debug.LogWarning("PathDotRenderer: Snap To Ground is on but Ground Mask is empty, " +
                             "so dots will hover at Grid Plane Y + Hover Offset.");
            warnedMask = true;
        }

        for (int i = 0; i < positions.Count; i++)
        {
            Vector3 p = positions[i];
            Quaternion rot = Quaternion.identity;

            if (snapToGround && groundMask.value != 0 &&
                Physics.Raycast(p + Vector3.up * rayStartHeight, Vector3.down, out RaycastHit hit,
                                rayMaxDistance, groundMask, QueryTriggerInteraction.Ignore))
            {
                p = hit.point + hit.normal * hoverOffset;
                if (alignToSurface) rot = Quaternion.FromToRotation(Vector3.up, hit.normal);
            }
            else
            {
                p.y += hoverOffset; // fallback: hover above the grid plane
            }

            GameObject dot = GetDot(i);
            dot.transform.SetPositionAndRotation(p, rot);
            dot.SetActive(true);
        }

        SetActiveCount(positions.Count);
    }

    /// <summary>
    /// Walks along the polyline (player -> waypoints) and drops a point every
    /// dotSpacing metres. The distance carries over corners, so spacing stays even.
    /// </summary>
    private void BuildPositions(IReadOnlyList<Vector3> path)
    {
        positions.Clear();
        if (path == null || path.Count == 0) return;

        float spacing = Mathf.Max(0.05f, dotSpacing);

        Vector3 a = pathfinder.PlayerPosition;
        a.y = pathfinder.gridPlaneY;

        float travelled = 0f;   // distance along the path covered by finished segments
        float nextDot = spacing; // distance along the path where the next dot goes

        for (int i = 0; i < path.Count && positions.Count < maxDots; i++)
        {
            Vector3 b = path[i];
            float segLen = Vector3.Distance(a, b);

            if (segLen > 1e-4f)
            {
                while (nextDot <= travelled + segLen && positions.Count < maxDots)
                {
                    float t = (nextDot - travelled) / segLen;
                    positions.Add(Vector3.Lerp(a, b, t));
                    nextDot += spacing;
                }
                travelled += segLen;
            }
            a = b;
        }

        // Always mark the destination itself.
        Vector3 end = path[path.Count - 1];
        if (positions.Count < maxDots &&
            (positions.Count == 0 || Vector3.Distance(positions[positions.Count - 1], end) > spacing * 0.25f))
        {
            positions.Add(end);
        }
    }

    // ------------------------------------------------------------------
    // Pooling
    // ------------------------------------------------------------------
    private GameObject GetDot(int index)
    {
        while (dots.Count <= index) dots.Add(CreateDot());
        return dots[index];
    }

    private GameObject CreateDot()
    {
        GameObject go;
        if (dotPrefab != null)
        {
            go = Instantiate(dotPrefab, container);
        }
        else
        {
            go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            go.transform.SetParent(container, false);
            go.transform.localScale = Vector3.one * dotSize;

            Collider col = go.GetComponent<Collider>();
            if (col != null) Destroy(col); // dots shouldn't block anything

            if (dotMaterial != null) go.GetComponent<Renderer>().sharedMaterial = dotMaterial;
        }
        go.name = "PathDot";
        go.SetActive(false);
        return go;
    }

    private void SetActiveCount(int count)
    {
        for (int i = count; i < dots.Count; i++)
            if (dots[i] != null) dots[i].SetActive(false);
    }
}