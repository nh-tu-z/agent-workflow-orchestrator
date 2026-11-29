using Orchestrator.Domain.Workspaces;
using Xunit;

namespace Orchestrator.Domain.UnitTests;

public sealed class WorkspaceTests
{
    [Theory]
    [InlineData("/Users/tuhngo/agent-workflow-orchestrator", "agent-workflow-orchestrator")]
    [InlineData("/Users/tuhngo/agent-workflow-orchestrator/", "agent-workflow-orchestrator")]
    [InlineData(@"D:\repos\agent-workflow-portal", "agent-workflow-portal")]
    [InlineData(@"D:\repos\agent-workflow-portal\", "agent-workflow-portal")]
    public void Create_WithoutExplicitName_ShouldDefaultNameToFolderName(string inputPath, string expectedName)
    {
        var result = Workspace.Create(inputPath);

        Assert.True(result.IsSuccess);
        Assert.Equal(expectedName, result.Value.Name);
        Assert.False(result.Value.FolderPath.EndsWith('/'));
        Assert.False(result.Value.FolderPath.EndsWith('\\'));
    }

    [Fact]
    public void Create_WithExplicitName_ShouldUseProvidedDisplayName()
    {
        var result = Workspace.Create("/Users/tuhngo/my-repo", "My Custom Workspace", "Core backend repo");

        Assert.True(result.IsSuccess);
        Assert.Equal("My Custom Workspace", result.Value.Name);
        Assert.Equal("Core backend repo", result.Value.Description);
    }

    [Fact]
    public void Create_WithEmptyFolderPath_ShouldReturnValidationFailure()
    {
        var result = Workspace.Create("   ");

        Assert.True(result.IsFailure);
        Assert.Equal("Workspaces.FolderPathRequired", result.Error.Code);
    }

    [Fact]
    public void Rename_WithValidName_ShouldUpdateNameAndTimestamp()
    {
        var workspace = Workspace.Create("/Users/tuhngo/my-repo").Value;

        var renameResult = workspace.Rename("Renamed Workspace", "Updated notes");

        Assert.True(renameResult.IsSuccess);
        Assert.Equal("Renamed Workspace", workspace.Name);
        Assert.Equal("Updated notes", workspace.Description);
        Assert.NotNull(workspace.UpdatedAtUtc);
    }
}

