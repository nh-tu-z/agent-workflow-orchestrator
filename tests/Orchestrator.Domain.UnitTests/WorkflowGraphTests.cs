using Orchestrator.Domain.Workflows;
using Xunit;

namespace Orchestrator.Domain.UnitTests;

public sealed class WorkflowGraphTests
{
    [Fact]
    public void Create_WithDefaultStarterGraph_ShouldSucceedAndOrderTopologically()
    {
        var result = Workflow.Create("Default Agent Pipeline", "Validates default starter DAG");

        Assert.True(result.IsSuccess);
        var order = result.Value.GetTopologicalExecutionOrder();
        Assert.Equal(3, order.Count);
        Assert.Equal("trigger_1", order[0].NodeId);
        Assert.Equal("agent_1", order[1].NodeId);
        Assert.Equal("output_1", order[2].NodeId);
    }

    [Fact]
    public void Create_WithCyclicEdges_ShouldReturnCyclicGraphDetectedError()
    {
        var nodes = new[]
        {
            new WorkflowNode("node_a", "Agent A", WorkflowNodeType.Agent, null, null, 0, 0),
            new WorkflowNode("node_b", "Agent B", WorkflowNodeType.Agent, null, null, 200, 0)
        };

        var cyclicEdges = new[]
        {
            new WorkflowEdge("e1", "node_a", "node_b"),
            new WorkflowEdge("e2", "node_b", "node_a")
        };

        var result = Workflow.Create("Cyclic Workflow", "Should fail DAG check", nodes, cyclicEdges);

        Assert.True(result.IsFailure);
        Assert.Equal(WorkflowErrors.CyclicGraphDetected.Code, result.Error.Code);
    }

    [Fact]
    public void Create_WithDanglingEdge_ShouldReturnDanglingEdgeError()
    {
        var nodes = new[]
        {
            new WorkflowNode("node_a", "Agent A", WorkflowNodeType.Agent, null, null, 0, 0)
        };

        var danglingEdges = new[]
        {
            new WorkflowEdge("e1", "node_a", "missing_node")
        };

        var result = Workflow.Create("Dangling Edge Workflow", "Should fail edge target check", nodes, danglingEdges);

        Assert.True(result.IsFailure);
        Assert.Equal(WorkflowErrors.DanglingEdge.Code, result.Error.Code);
    }
}
