using Orchestrator.Domain.Common;

namespace Orchestrator.Domain.Workflows;

public enum WorkflowNodeType
{
    Trigger = 0,
    Agent = 1,
    Condition = 2,
    Tool = 3,
    Output = 4
}

public enum WorkflowStatus
{
    Draft = 0,
    Published = 1,
    Archived = 2
}

public sealed record WorkflowNode(
    string NodeId,
    string Label,
    WorkflowNodeType Type,
    Guid? AgentId,
    string? PromptTemplate,
    double PositionX,
    double PositionY,
    IReadOnlyDictionary<string, string>? Config = null);

public sealed record WorkflowEdge(
    string EdgeId,
    string SourceNodeId,
    string TargetNodeId,
    string? ConditionExpression = null,
    string? Label = null);

public static class WorkflowErrors
{
    public static Error NotFound(Guid id) =>
        Error.NotFound("Workflows.NotFound", $"Workflow with ID '{id}' was not found.");

    public static readonly Error EmptyGraph =
        Error.Validation("Workflows.EmptyGraph", "A workflow graph must contain at least one node.");

    public static readonly Error DuplicateNodeId =
        Error.Validation("Workflows.DuplicateNodeId", "All nodes in a workflow graph must have unique IDs.");

    public static readonly Error DanglingEdge =
        Error.Validation("Workflows.DanglingEdge", "An edge references a source or target node that does not exist in the graph.");

    public static readonly Error CyclicGraphDetected =
        Error.Validation("Workflows.CyclicGraphDetected", "Workflow graph contains a directed cycle (DAG violation).");
}

public sealed class Workflow : AggregateRoot<Guid>
{
    private readonly List<WorkflowNode> _nodes = [];
    private readonly List<WorkflowEdge> _edges = [];

    private Workflow()
    {
    }

    private Workflow(
        Guid id,
        string name,
        string description,
        WorkflowStatus status,
        int version,
        IEnumerable<WorkflowNode> nodes,
        IEnumerable<WorkflowEdge> edges) : base(id)
    {
        Name = name;
        Description = description;
        Status = status;
        Version = version;
        _nodes.AddRange(nodes);
        _edges.AddRange(edges);
    }

    public string Name { get; private set; } = string.Empty;
    public string Description { get; private set; } = string.Empty;
    public WorkflowStatus Status { get; private set; } = WorkflowStatus.Draft;
    public int Version { get; private set; } = 1;
    public IReadOnlyList<WorkflowNode> Nodes => _nodes.AsReadOnly();
    public IReadOnlyList<WorkflowEdge> Edges => _edges.AsReadOnly();

    public static Result<Workflow> Create(
        string name,
        string description,
        IEnumerable<WorkflowNode>? nodes = null,
        IEnumerable<WorkflowEdge>? edges = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return Result.Failure<Workflow>(Error.Validation("Workflows.NameRequired", "Workflow name is required."));
        }

        var nodeList = (nodes ?? GetDefaultStarterNodes()).ToList();
        var edgeList = (edges ?? GetDefaultStarterEdges()).ToList();

        var validationResult = ValidateGraphTopology(nodeList, edgeList);
        if (validationResult.IsFailure)
        {
            return Result.Failure<Workflow>(validationResult.Error);
        }

        var workflow = new Workflow(
            Guid.NewGuid(),
            name.Trim(),
            description.Trim(),
            WorkflowStatus.Draft,
            1,
            nodeList,
            edgeList);

        return Result.Success(workflow);
    }

    public Result UpdateGraph(
        string? name,
        string? description,
        WorkflowStatus? status,
        IReadOnlyCollection<WorkflowNode> nodes,
        IReadOnlyCollection<WorkflowEdge> edges)
    {
        var validation = ValidateGraphTopology(nodes, edges);
        if (validation.IsFailure)
        {
            return validation;
        }

        if (!string.IsNullOrWhiteSpace(name))
        {
            Name = name.Trim();
        }

        if (description is not null)
        {
            Description = description.Trim();
        }

        if (status.HasValue)
        {
            Status = status.Value;
        }

        _nodes.Clear();
        _nodes.AddRange(nodes);

        _edges.Clear();
        _edges.AddRange(edges);

        Version++;
        Touch();
        return Result.Success();
    }

    public static Result ValidateGraphTopology(
        IReadOnlyCollection<WorkflowNode> nodes,
        IReadOnlyCollection<WorkflowEdge> edges)
    {
        if (nodes.Count == 0)
        {
            return Result.Failure(WorkflowErrors.EmptyGraph);
        }

        var nodeIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (string.IsNullOrWhiteSpace(node.NodeId) || !nodeIds.Add(node.NodeId))
            {
                return Result.Failure(WorkflowErrors.DuplicateNodeId);
            }
        }

        var adjacency = nodeIds.ToDictionary(id => id, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var edge in edges)
        {
            if (!nodeIds.Contains(edge.SourceNodeId) || !nodeIds.Contains(edge.TargetNodeId))
            {
                return Result.Failure(WorkflowErrors.DanglingEdge);
            }

            adjacency[edge.SourceNodeId].Add(edge.TargetNodeId);
        }

        // Cycle detection via 3-color DFS (0 = unvisited, 1 = visiting, 2 = visited)
        var visitState = nodeIds.ToDictionary(id => id, _ => 0, StringComparer.Ordinal);

        foreach (var nodeId in nodeIds)
        {
            if (visitState[nodeId] == 0 && HasCycleDfs(nodeId, adjacency, visitState))
            {
                return Result.Failure(WorkflowErrors.CyclicGraphDetected);
            }
        }

        return Result.Success();
    }

    public IReadOnlyList<WorkflowNode> GetTopologicalExecutionOrder()
    {
        var nodeMap = _nodes.ToDictionary(n => n.NodeId, StringComparer.Ordinal);
        var inDegree = _nodes.ToDictionary(n => n.NodeId, _ => 0, StringComparer.Ordinal);
        var adjacency = _nodes.ToDictionary(n => n.NodeId, _ => new List<string>(), StringComparer.Ordinal);

        foreach (var edge in _edges)
        {
            if (adjacency.TryGetValue(edge.SourceNodeId, out var neighbors) && inDegree.ContainsKey(edge.TargetNodeId))
            {
                neighbors.Add(edge.TargetNodeId);
                inDegree[edge.TargetNodeId]++;
            }
        }

        var queue = new Queue<string>(inDegree.Where(kv => kv.Value == 0).Select(kv => kv.Key));
        var ordered = new List<WorkflowNode>(_nodes.Count);

        while (queue.Count > 0)
        {
            var currentId = queue.Dequeue();
            ordered.Add(nodeMap[currentId]);

            foreach (var neighborId in adjacency[currentId])
            {
                inDegree[neighborId]--;
                if (inDegree[neighborId] == 0)
                {
                    queue.Enqueue(neighborId);
                }
            }
        }

        return ordered;
    }

    private static bool HasCycleDfs(
        string current,
        IReadOnlyDictionary<string, List<string>> adjacency,
        IDictionary<string, int> visitState)
    {
        visitState[current] = 1;

        foreach (var neighbor in adjacency[current])
        {
            var state = visitState[neighbor];
            if (state == 1)
            {
                return true;
            }

            if (state == 0 && HasCycleDfs(neighbor, adjacency, visitState))
            {
                return true;
            }
        }

        visitState[current] = 2;
        return false;
    }

    private static IReadOnlyList<WorkflowNode> GetDefaultStarterNodes() =>
    [
        new("trigger_1", "Workflow Trigger", WorkflowNodeType.Trigger, null, null, 80, 180),
        new("agent_1", "Planner Agent", WorkflowNodeType.Agent, null, "Analyze the user request and create an execution plan.", 380, 180),
        new("output_1", "Final Output", WorkflowNodeType.Output, null, null, 680, 180)
    ];

    private static IReadOnlyList<WorkflowEdge> GetDefaultStarterEdges() =>
    [
        new("edge_1", "trigger_1", "agent_1", null, "Input"),
        new("edge_2", "agent_1", "output_1", null, "Result")
    ];
}
