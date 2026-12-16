using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Grid-based A* pathfinding for a 2D Unity scene.
///
/// SETUP
///  1. Attach this script to an empty GameObject placed at the CENTER of your plane.
///  2. Assign Player (and optionally Target) in the Inspector.
///     If Target is left empty, the script finds the first object on the "Target" layer.
///  3. Set Hazard Mask to the "Hazard" layer.
///  4. Hazards need a Collider2D (e.g. CircleCollider2D) so Physics2D can detect them.
///  5. Set Grid World Size to cover your plane. Smaller Cell Size = smoother paths but slower.
///
/// Press Play. The path is computed at start (nothing moves); press Jump to recompute
/// (e.g. after moving a hazard). Enable Gizmos to see the grid and path.
/// Other scripts can read the result through the public Path property.
/// </summary>
public class AStarPathfinder : MonoBehaviour
{
    [Header("Scene References")]
    public Transform player;
    public Transform target;
    public LayerMask hazardMask;
    [SerializeField] private InputActionAsset inputActions;

    [Header("Grid Settings")]
    public Vector2 gridWorldSize = new Vector2(20f, 12f);
    public float cellSize = 0.5f;
    [Tooltip("Player radius in world units. Added to the hazard check for a safety margin.")]
    public float agentRadius = 0.25f;

    [Header("Debug")]
    public bool drawGrid = true;

    // ------------------------------------------------------------------
    // Node: one cell of the grid
    // ------------------------------------------------------------------
    private class Node
    {
        public Vector2Int coord;     // (x, y) index in the grid
        public Vector2 worldPos;     // center of the cell in world space
        public bool walkable;

        public float g;              // cost from start to this node
        public float h;              // heuristic estimate to the target
        public float f => g + h;     // total estimated cost
        public Node parent;          // used to rebuild the path

        public Node(Vector2Int coord, Vector2 worldPos, bool walkable)
        {
            this.coord = coord;
            this.worldPos = worldPos;
            this.walkable = walkable;
        }
    }

    private Node[,] grid;
    private int gridCountX, gridCountY;
    private Vector2 gridOrigin;      // bottom-left corner of the grid in world space

    private List<Vector2> currentPath = new List<Vector2>();
    private InputAction jumpAction;

    /// <summary>The most recently computed path as world-space waypoints (empty if none).</summary>
    public IReadOnlyList<Vector2> Path => currentPath;

    private const float StraightCost = 1f;
    private const float DiagonalCost = 1.41421356f;

    // ------------------------------------------------------------------
    // Unity lifecycle
    // ------------------------------------------------------------------
    private void Start()
    {
        if (target == null) target = FindObjectOnLayer("Target");
        RecalculatePath();
    }

    private void OnEnable()
    {
        if (inputActions == null)
        {
            Debug.LogError("AStarPathfinder: Input Actions asset is not assigned.", this);
            return;
        }

        jumpAction = inputActions.FindAction("Jump");
        if (jumpAction == null)
        {
            Debug.LogError("AStarPathfinder: the Input Actions asset does not contain a 'Jump' action.", this);
            return;
        }

        jumpAction.Enable();
    }

    private void OnDisable()
    {
        jumpAction?.Disable();
    }

    private void Update()
    {
        // Recompute on demand (e.g. after moving a hazard). Remove if not needed.
        if (jumpAction != null && jumpAction.WasPressedThisFrame()) RecalculatePath();
    }

    // ------------------------------------------------------------------
    // Public API
    // ------------------------------------------------------------------
    public void RecalculatePath()
    {
        if (player == null || target == null)
        {
            Debug.LogWarning("AStarPathfinder: player or target is missing.");
            return;
        }

        BuildGrid();
        currentPath = FindPath(player.position, target.position);

        if (currentPath == null || currentPath.Count == 0)
        {
            currentPath = new List<Vector2>();
            Debug.Log("AStarPathfinder: no path found.");
        }
    }

    // ------------------------------------------------------------------
    // Step 1: turn the continuous plane into a grid of nodes
    // ------------------------------------------------------------------
    private void BuildGrid()
    {
        gridCountX = Mathf.Max(1, Mathf.CeilToInt(gridWorldSize.x / cellSize));
        gridCountY = Mathf.Max(1, Mathf.CeilToInt(gridWorldSize.y / cellSize));
        gridOrigin = (Vector2)transform.position - new Vector2(gridCountX, gridCountY) * cellSize * 0.5f;

        grid = new Node[gridCountX, gridCountY];

        // A cell is blocked if a hazard overlaps a circle around its center.
        float checkRadius = cellSize * 0.5f + agentRadius;

        for (int x = 0; x < gridCountX; x++)
        {
            for (int y = 0; y < gridCountY; y++)
            {
                Vector2 worldPos = gridOrigin + new Vector2((x + 0.5f) * cellSize, (y + 0.5f) * cellSize);
                bool walkable = Physics2D.OverlapCircle(worldPos, checkRadius, hazardMask) == null;
                grid[x, y] = new Node(new Vector2Int(x, y), worldPos, walkable);
            }
        }
    }

    // ------------------------------------------------------------------
    // Step 2: the A* algorithm itself
    // ------------------------------------------------------------------
    private List<Vector2> FindPath(Vector2 startWorld, Vector2 targetWorld)
    {
        Node startNode = NodeFromWorld(startWorld);
        Node targetNode = NodeFromWorld(targetWorld);

        // The player's own cell may overlap a hazard margin; we still allow starting there.
        if (!targetNode.walkable) return null;

        // Open set: discovered nodes waiting to be explored.
        // (A List with a linear search is simplest to learn. For big grids,
        //  swap this for a binary heap / priority queue.)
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

            // Reached the goal: walk the parents back to build the path.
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

    // Octile distance: exact cost on an empty grid with 8-way movement,
    // so it never overestimates (admissible).
    private float Heuristic(Node a, Node b)
    {
        int dx = Mathf.Abs(a.coord.x - b.coord.x);
        int dy = Mathf.Abs(a.coord.y - b.coord.y);
        int straight = Mathf.Abs(dx - dy);
        int diagonal = Mathf.Min(dx, dy);
        return DiagonalCost * diagonal + StraightCost * straight;
    }

    private IEnumerable<Node> GetNeighbors(Node node)
    {
        for (int dx = -1; dx <= 1; dx++)
        {
            for (int dy = -1; dy <= 1; dy++)
            {
                if (dx == 0 && dy == 0) continue;

                int nx = node.coord.x + dx;
                int ny = node.coord.y + dy;
                if (nx < 0 || ny < 0 || nx >= gridCountX || ny >= gridCountY) continue;

                // Prevent cutting corners: a diagonal move is only allowed if
                // both adjacent straight cells are walkable.
                if (dx != 0 && dy != 0)
                {
                    if (!grid[node.coord.x + dx, node.coord.y].walkable ||
                        !grid[node.coord.x, node.coord.y + dy].walkable) continue;
                }

                yield return grid[nx, ny];
            }
        }
    }

    private List<Vector2> RetracePath(Node start, Node end)
    {
        List<Vector2> path = new List<Vector2>();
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
    private Node NodeFromWorld(Vector2 worldPos)
    {
        int x = Mathf.Clamp(Mathf.FloorToInt((worldPos.x - gridOrigin.x) / cellSize), 0, gridCountX - 1);
        int y = Mathf.Clamp(Mathf.FloorToInt((worldPos.y - gridOrigin.y) / cellSize), 0, gridCountY - 1);
        return grid[x, y];
    }

    private Transform FindObjectOnLayer(string layerName)
    {
        int layer = LayerMask.NameToLayer(layerName);
        foreach (GameObject go in FindObjectsByType<GameObject>())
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
                Gizmos.DrawCube(n.worldPos, Vector3.one * cellSize * 0.9f);
            }
        }

        if (currentPath != null && currentPath.Count > 0)
        {
            Gizmos.color = Color.green;
            Vector3 prev = player != null ? player.position : (Vector3)currentPath[0];
            foreach (Vector2 p in currentPath)
            {
                Gizmos.DrawLine(prev, p);
                Gizmos.DrawSphere(p, cellSize * 0.15f);
                prev = p;
            }
        }
    }
}