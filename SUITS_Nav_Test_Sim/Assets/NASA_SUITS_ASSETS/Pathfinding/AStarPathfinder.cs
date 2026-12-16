using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UwbSim;

/// <summary>
/// Grid-based A* pathfinding on the XZ (ground) plane of a 3D Unity scene.
///
/// WHERE THE DATA COMES FROM
///  - Player position: the UWB position parsed by UwbReceiver (receiver.Latest).
///  - Grid extent: the bounding box of the UWB anchors (beacons), so the grid is
///    pinned to the same physical points the position system measures from.
///
/// SETUP
///  1. Attach this script to any GameObject.
///  2. Assign the Receiver (UwbReceiver) and drag in all UwbAnchor objects.
///  3. Assign Target (optional: if empty, the first object on the "Target" layer is used).
///  4. Set Hazard Mask to the "Hazard" layer. Hazards need 3D Colliders (Box, Sphere, ...).
///  5. Set Grid Plane Y to the floor height of your level.
///
/// The path is computed once the first valid UWB fix arrives, then every
/// Auto Recalculate Interval seconds (0 = off), and whenever you press the
/// "jump" action (Space). Other scripts can read the result through Path.
/// </summary>
public class AStarPathfinder : MonoBehaviour
{
    [Header("UWB Sources")]
    public UwbReceiver receiver;
    [Tooltip("The beacons that define the grid. Needs at least 2 (3+ non-collinear recommended).")]
    public UwbAnchor[] anchors;
    [Tooltip("Ignore position fixes below this quality factor (0-100).")]
    [Range(0, 100)] public int minQuality = 50;
    [Tooltip("Added to the UWB position to get Unity world space. Leave at zero if the UWB frame already matches your scene.")]
    public Vector3 uwbToWorldOffset = Vector3.zero;

    [Header("Scene References")]
    public Transform target;
    public LayerMask hazardMask;

    [Header("Grid Settings")]
    [Tooltip("Cell size in metres. Smaller = smoother paths but slower.")]
    public float cellSize = 0.5f;
    [Tooltip("Extra margin added around the anchor bounding box, in metres.")]
    public float anchorPadding = 0f;
    [Tooltip("World Y of the floor the grid lies on.")]
    public float gridPlaneY = 0f;
    [Tooltip("How tall a hazard check is, measured up from the grid plane.")]
    public float hazardCheckHeight = 2f;
    [Tooltip("Agent radius in metres. Added to the hazard check for a safety margin.")]
    public float agentRadius = 0.25f;
    [Tooltip("Also stretch the grid to cover the player and target if they are outside the beacons' bounding box. " +
             "Off keeps the grid strictly pinned to the beacons.")]
    public bool expandGridToIncludeEndpoints = false;

    [Header("Path Shaping")]
    [Tooltip("Remove unnecessary waypoints so the path cuts straight across open space (any-angle) " +
             "instead of following 8-direction grid moves.")]
    public bool smoothPath = true;

    [Header("Recalculation")]
    [Tooltip("Seconds between automatic recalculations. 0 = only on first fix and on the jump action.")]
    public float autoRecalculateInterval = 0.5f;

    [Header("Debug")]
    public bool drawGrid = true;

    // ------------------------------------------------------------------
    // Node: one cell of the grid
    // ------------------------------------------------------------------
    private class Node
    {
        public Vector2Int coord;     // (x, z) index in the grid  (coord.y is the Z index)
        public Vector3 worldPos;     // center of the cell in world space (at gridPlaneY)
        public bool walkable;

        public float g;              // cost from start to this node
        public float h;              // heuristic estimate to the target
        public float f => g + h;     // total estimated cost
        public Node parent;          // used to rebuild the path

        public Node(Vector2Int coord, Vector3 worldPos, bool walkable)
        {
            this.coord = coord;
            this.worldPos = worldPos;
            this.walkable = walkable;
        }
    }

    private Node[,] grid;
    private int gridCountX, gridCountZ;
    private Vector2 gridOrigin;      // min (x, z) corner of the grid in world space

    private List<Vector3> currentPath = new List<Vector3>();  // final (smoothed) path
    private List<Vector3> rawPath = new List<Vector3>();      // straight out of A*, for debug drawing
    private bool warnedOutside;
    private InputAction jumpAction;

    private Vector3 playerPosition;  // last good UWB fix, in Unity world space
    private bool hasFix;
    private bool computedOnce;
    private float nextRecalcTime;

    /// <summary>The most recently computed path as world-space waypoints (empty if none).</summary>
    public IReadOnlyList<Vector3> Path => currentPath;

    /// <summary>The last accepted UWB position, in Unity world space.</summary>
    public Vector3 PlayerPosition => playerPosition;

    private const float StraightCost = 1f;
    private const float DiagonalCost = 1.41421356f;

    // ------------------------------------------------------------------
    // Unity lifecycle
    // ------------------------------------------------------------------
    private void Start()
    {
        if (target == null) target = FindObjectOnLayer("Target");
        if (receiver == null) Debug.LogWarning("AStarPathfinder: no UwbReceiver assigned.");
        if (anchors == null || anchors.Length < 2) Debug.LogWarning("AStarPathfinder: assign at least 2 UwbAnchors.");
    }

    private void OnEnable()
    {
        jumpAction = new InputAction("jump", InputActionType.Button, "<Keyboard>/space");
        jumpAction.Enable();
    }

    private void OnDisable()
    {
        jumpAction?.Dispose();
        jumpAction = null;
    }

    private void Update()
    {
        bool gotFix = TryUpdatePlayerPosition();
        if (!gotFix) return; // nothing to path from yet

        bool manual = jumpAction != null && jumpAction.WasPressedThisFrame();
        bool timer = autoRecalculateInterval > 0f && Time.time >= nextRecalcTime;

        if (!computedOnce || manual || timer) RecalculatePath();
    }

    // ------------------------------------------------------------------
    // UWB input: read the latest parsed frame and keep the last good position
    // ------------------------------------------------------------------
    private bool TryUpdatePlayerPosition()
    {
        LocationFrame f = receiver != null ? receiver.Latest : null;
        if (f != null && f.hasPosition && f.position.qf >= minQuality)
        {
            // UWB is Z-up; convert to Unity's Y-up. Only X and Z are used for the grid.
            playerPosition = UwbCoords.ToUnity(receiver.myPosition) + uwbToWorldOffset;
            hasFix = true;
        }
        return hasFix; // if this frame had no fix, keep using the last good one
    }

    // ------------------------------------------------------------------
    // Public API
    // ------------------------------------------------------------------
    public void RecalculatePath()
    {
        computedOnce = true;
        nextRecalcTime = Time.time + autoRecalculateInterval;

        if (!hasFix || target == null)
        {
            Debug.LogWarning("AStarPathfinder: no UWB fix yet, or target is missing.");
            return;
        }

        if (!BuildGrid()) return;

        // Lookups clamp to the grid edge, so an endpoint outside the grid silently cuts the path short.
        bool outside = !IsInsideGrid(playerPosition) || !IsInsideGrid(target.position);
        if (outside && !warnedOutside)
        {
            Debug.LogWarning("AStarPathfinder: the player or target is outside the anchor-defined grid, so the path " +
                             "is cut off at the grid edge. Move the anchors, raise Anchor Padding, or enable " +
                             "Expand Grid To Include Endpoints.");
        }
        warnedOutside = outside;

        rawPath = FindPath(playerPosition, target.position);

        if (rawPath == null || rawPath.Count == 0)
        {
            rawPath = new List<Vector3>();
            currentPath = new List<Vector3>();
            Debug.Log("AStarPathfinder: no path found.");
            return;
        }

        currentPath = smoothPath ? SmoothPath(playerPosition, rawPath) : new List<Vector3>(rawPath);
    }

    // ------------------------------------------------------------------
    // Step 1: turn the area between the beacons into a grid of nodes
    // ------------------------------------------------------------------
    private bool BuildGrid()
    {
        // The grid's corners come from the anchors' bounding box on the ground plane.
        float minX = float.MaxValue, maxX = float.MinValue;
        float minZ = float.MaxValue, maxZ = float.MinValue;
        int valid = 0;

        if (anchors != null)
        {
            foreach (UwbAnchor a in anchors)
            {
                if (a == null) continue;
                Vector3 p = a.transform.position;
                minX = Mathf.Min(minX, p.x); maxX = Mathf.Max(maxX, p.x);
                minZ = Mathf.Min(minZ, p.z); maxZ = Mathf.Max(maxZ, p.z);
                valid++;
            }
        }

        if (valid < 2)
        {
            Debug.LogWarning("AStarPathfinder: need at least 2 anchors to define the grid.");
            return false;
        }

        if (expandGridToIncludeEndpoints)
        {
            Vector3[] extra = { playerPosition, target.position };
            foreach (Vector3 p in extra)
            {
                minX = Mathf.Min(minX, p.x); maxX = Mathf.Max(maxX, p.x);
                minZ = Mathf.Min(minZ, p.z); maxZ = Mathf.Max(maxZ, p.z);
            }
        }

        minX -= anchorPadding; maxX += anchorPadding;
        minZ -= anchorPadding; maxZ += anchorPadding;

        gridCountX = Mathf.Max(1, Mathf.CeilToInt((maxX - minX) / cellSize));
        gridCountZ = Mathf.Max(1, Mathf.CeilToInt((maxZ - minZ) / cellSize));
        gridOrigin = new Vector2(minX, minZ);

        grid = new Node[gridCountX, gridCountZ];

        // A cell is blocked if a hazard overlaps a box around its center.
        float halfXZ = cellSize * 0.5f + agentRadius;
        Vector3 halfExtents = new Vector3(halfXZ, hazardCheckHeight * 0.5f, halfXZ);

        for (int x = 0; x < gridCountX; x++)
        {
            for (int z = 0; z < gridCountZ; z++)
            {
                Vector3 worldPos = new Vector3(
                    gridOrigin.x + (x + 0.5f) * cellSize,
                    gridPlaneY,
                    gridOrigin.y + (z + 0.5f) * cellSize);

                Vector3 checkCenter = worldPos + Vector3.up * (hazardCheckHeight * 0.5f);
                bool walkable = !Physics.CheckBox(checkCenter, halfExtents, Quaternion.identity,
                                                  hazardMask, QueryTriggerInteraction.Ignore);

                grid[x, z] = new Node(new Vector2Int(x, z), worldPos, walkable);
            }
        }
        return true;
    }

    // ------------------------------------------------------------------
    // Step 2: the A* algorithm itself (unchanged logic from the 2D version)
    // ------------------------------------------------------------------
    private List<Vector3> FindPath(Vector3 startWorld, Vector3 targetWorld)
    {
        Node startNode = NodeFromWorld(startWorld);
        Node targetNode = NodeFromWorld(targetWorld);

        // The player's own cell may overlap a hazard margin; we still allow starting there.
        if (!targetNode.walkable) return null;

        List<Node> openSet = new List<Node>();
        HashSet<Node> closedSet = new HashSet<Node>();

        startNode.g = 0;
        startNode.h = Heuristic(startNode, targetNode);
        openSet.Add(startNode);

        while (openSet.Count > 0)
        {
            // Pick the node with the lowest f (break ties with lowest h).
            Node current = openSet[0];
            for (int i = 1; i < openSet.Count; i++)
            {
                if (openSet[i].f < current.f ||
                    (Mathf.Approximately(openSet[i].f, current.f) && openSet[i].h < current.h))
                {
                    current = openSet[i];
                }
            }

            openSet.Remove(current);
            closedSet.Add(current);

            if (current == targetNode) return RetracePath(startNode, targetNode);

            foreach (Node neighbor in GetNeighbors(current))
            {
                if (!neighbor.walkable || closedSet.Contains(neighbor)) continue;

                float stepCost = (neighbor.coord.x != current.coord.x && neighbor.coord.y != current.coord.y)
                    ? DiagonalCost : StraightCost;
                float newG = current.g + stepCost;

                bool inOpen = openSet.Contains(neighbor);
                if (!inOpen || newG < neighbor.g)
                {
                    neighbor.g = newG;
                    neighbor.h = Heuristic(neighbor, targetNode);
                    neighbor.parent = current;
                    if (!inOpen) openSet.Add(neighbor);
                }
            }
        }

        return null; // open set exhausted: the target is unreachable
    }

    // Octile distance: exact cost on an empty grid with 8-way movement (admissible).
    private float Heuristic(Node a, Node b)
    {
        int dx = Mathf.Abs(a.coord.x - b.coord.x);
        int dz = Mathf.Abs(a.coord.y - b.coord.y);
        int straight = Mathf.Abs(dx - dz);
        int diagonal = Mathf.Min(dx, dz);
        return DiagonalCost * diagonal + StraightCost * straight;
    }

    private IEnumerable<Node> GetNeighbors(Node node)
    {
        for (int dx = -1; dx <= 1; dx++)
        {
            for (int dz = -1; dz <= 1; dz++)
            {
                if (dx == 0 && dz == 0) continue;

                int nx = node.coord.x + dx;
                int nz = node.coord.y + dz;
                if (nx < 0 || nz < 0 || nx >= gridCountX || nz >= gridCountZ) continue;

                // Prevent cutting corners: a diagonal move is only allowed if
                // both adjacent straight cells are walkable.
                if (dx != 0 && dz != 0)
                {
                    if (!grid[node.coord.x + dx, node.coord.y].walkable ||
                        !grid[node.coord.x, node.coord.y + dz].walkable) continue;
                }

                yield return grid[nx, nz];
            }
        }
    }

    private List<Vector3> RetracePath(Node start, Node end)
    {
        List<Vector3> path = new List<Vector3>();
        Node current = end;
        while (current != start)
        {
            path.Add(current.worldPos);
            current = current.parent;
        }
        path.Reverse();
        return path;
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------
    // Positions outside the grid (e.g. UWB noise near the edge) clamp to the nearest edge cell.
    private Node NodeFromWorld(Vector3 worldPos)
    {
        int x = Mathf.Clamp(Mathf.FloorToInt((worldPos.x - gridOrigin.x) / cellSize), 0, gridCountX - 1);
        int z = Mathf.Clamp(Mathf.FloorToInt((worldPos.z - gridOrigin.y) / cellSize), 0, gridCountZ - 1);
        return grid[x, z];
    }

    private bool IsInsideGrid(Vector3 w)
    {
        return w.x >= gridOrigin.x && w.x <= gridOrigin.x + gridCountX * cellSize &&
               w.z >= gridOrigin.y && w.z <= gridOrigin.y + gridCountZ * cellSize;
    }

    // ------------------------------------------------------------------
    // Path smoothing ("string pulling")
    // From the current anchor point, jump to the farthest waypoint that is still
    // visible across walkable cells, drop everything in between, and repeat.
    // This turns "diagonal then long straight run" into one direct line.
    // ------------------------------------------------------------------
    private List<Vector3> SmoothPath(Vector3 start, List<Vector3> raw)
    {
        List<Vector3> result = new List<Vector3>();
        Vector3 from = start;
        int i = 0;

        while (i < raw.Count)
        {
            int far = i; // the next cell is always reachable
            for (int j = raw.Count - 1; j > i; j--)
            {
                if (HasLineOfSight(from, raw[j])) { far = j; break; }
            }
            result.Add(raw[far]);
            from = raw[far];
            i = far + 1;
        }

        // End exactly on the target instead of its cell center, if that stays clear.
        if (target != null && IsInsideGrid(target.position))
        {
            Vector3 exact = new Vector3(target.position.x, gridPlaneY, target.position.z);
            Vector3 prev = result.Count > 1 ? result[result.Count - 2] : start;
            if (HasLineOfSight(prev, exact)) result[result.Count - 1] = exact;
        }

        return result;
    }

    // Samples along the segment (4 samples per cell) and checks every cell it crosses.
    // The starting cell is ignored so a player standing in a hazard margin can still leave it.
    private bool HasLineOfSight(Vector3 a, Vector3 b)
    {
        Vector2 a2 = new Vector2(a.x, a.z);
        Vector2 b2 = new Vector2(b.x, b.z);
        int steps = Mathf.Max(1, Mathf.CeilToInt(Vector2.Distance(a2, b2) / (cellSize * 0.25f)));
        Node startCell = NodeFromWorld(a);

        for (int s = 1; s <= steps; s++)
        {
            Vector2 p = Vector2.Lerp(a2, b2, (float)s / steps);
            Node n = NodeFromWorld(new Vector3(p.x, gridPlaneY, p.y));
            if (n != startCell && !n.walkable) return false;
        }
        return true;
    }

    private Transform FindObjectOnLayer(string layerName)
    {
        int layer = LayerMask.NameToLayer(layerName);
        foreach (GameObject go in FindObjectsOfType<GameObject>())
        {
            if (go.layer == layer) return go.transform;
        }
        Debug.LogWarning($"AStarPathfinder: no object found on layer '{layerName}'.");
        return null;
    }

    // ------------------------------------------------------------------
    // Visual debugging
    // ------------------------------------------------------------------
    private void OnDrawGizmos()
    {
        if (drawGrid && grid != null)
        {
            foreach (Node n in grid)
            {
                Gizmos.color = n.walkable ? new Color(1, 1, 1, 0.1f) : new Color(1, 0, 0, 0.4f);
                Gizmos.DrawCube(n.worldPos, new Vector3(cellSize * 0.9f, 0.02f, cellSize * 0.9f));
            }

            // Outline of the anchor-defined area
            Gizmos.color = Color.cyan;
            Vector3 size = new Vector3(gridCountX * cellSize, 0.02f, gridCountZ * cellSize);
            Vector3 center = new Vector3(gridOrigin.x + size.x * 0.5f, gridPlaneY, gridOrigin.y + size.z * 0.5f);
            Gizmos.DrawWireCube(center, size);
        }

        Vector3 playerOnPlane = new Vector3(playerPosition.x, gridPlaneY, playerPosition.z);

        // Raw A* path (yellow) so you can compare it against the smoothed one
        if (smoothPath && rawPath != null && rawPath.Count > 0)
        {
            Gizmos.color = Color.yellow;
            Vector3 rprev = hasFix ? playerOnPlane : rawPath[0];
            foreach (Vector3 p in rawPath)
            {
                Gizmos.DrawLine(rprev, p);
                rprev = p;
            }
        }

        // Final path (green)
        if (currentPath != null && currentPath.Count > 0)
        {
            Gizmos.color = Color.green;
            Vector3 prev = hasFix ? playerOnPlane : currentPath[0];
            foreach (Vector3 p in currentPath)
            {
                Gizmos.DrawLine(prev, p);
                Gizmos.DrawSphere(p, cellSize * 0.15f);
                prev = p;
            }
        }

        // Where the pathfinder believes the player (blue) and target (magenta) are
        if (hasFix)
        {
            Gizmos.color = Color.blue;
            Gizmos.DrawSphere(playerOnPlane, cellSize * 0.25f);
        }
        if (target != null)
        {
            Gizmos.color = Color.magenta;
            Gizmos.DrawSphere(new Vector3(target.position.x, gridPlaneY, target.position.z), cellSize * 0.25f);
        }
    }
}