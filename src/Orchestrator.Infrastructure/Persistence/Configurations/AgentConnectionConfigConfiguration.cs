using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Orchestrator.Domain.AgentConfigs;

namespace Orchestrator.Infrastructure.Persistence.Configurations;

public sealed class AgentConnectionConfigConfiguration : IEntityTypeConfiguration<AgentConnectionConfig>
{
    public void Configure(EntityTypeBuilder<AgentConnectionConfig> builder)
    {
        builder.ToTable("agent_connection_configs");

        builder.HasKey(x => x.Id);

        builder.Property(x => x.Id)
            .HasColumnName("id")
            .ValueGeneratedNever();

        builder.Property(x => x.DisplayName)
            .HasColumnName("display_name")
            .HasMaxLength(120)
            .IsRequired();

        builder.Property(x => x.ProviderType)
            .HasColumnName("provider_type")
            .HasConversion<string>()
            .HasMaxLength(40)
            .IsRequired();

        builder.Property(x => x.ConnectionMode)
            .HasColumnName("connection_mode")
            .HasConversion<string>()
            .HasMaxLength(30)
            .HasDefaultValue(AntigravityConnectionMode.DirectApi)
            .IsRequired();

        builder.Property(x => x.CredentialSource)
            .HasColumnName("credential_source")
            .HasConversion<string>()
            .HasMaxLength(40)
            .IsRequired();

        builder.Property(x => x.CliExecutablePath)
            .HasColumnName("cli_executable_path")
            .HasMaxLength(500);

        builder.Property(x => x.CliExecutionMode)
            .HasColumnName("cli_execution_mode")
            .HasConversion<string>()
            .HasMaxLength(30)
            .HasDefaultValue(AgyCliExecutionMode.Auto)
            .IsRequired();

        builder.Property(x => x.CliWorkingDirectory)
            .HasColumnName("cli_working_directory")
            .HasMaxLength(500);

        builder.Property(x => x.CliTimeoutSeconds)
            .HasColumnName("cli_timeout_seconds")
            .HasDefaultValue(AgentConnectionConfig.DefaultCliTimeoutSeconds)
            .IsRequired();

        builder.Property(x => x.CliSandboxEnabled)
            .HasColumnName("cli_sandbox_enabled")
            .HasDefaultValue(true)
            .IsRequired();

        builder.Property(x => x.CliSkipPermissions)
            .HasColumnName("cli_skip_permissions")
            .HasDefaultValue(false)
            .IsRequired();

        builder.Property(x => x.LocalCredentialPath)
            .HasColumnName("local_credential_path")
            .HasMaxLength(500);

        builder.Property(x => x.AccessToken)
            .HasColumnName("access_token");

        builder.Property(x => x.RefreshToken)
            .HasColumnName("refresh_token");

        builder.Property(x => x.AccessTokenExpiryUtc)
            .HasColumnName("access_token_expiry_utc");

        builder.Property(x => x.OAuthClientId)
            .HasColumnName("oauth_client_id")
            .HasMaxLength(255);

        builder.Property(x => x.OAuthClientSecret)
            .HasColumnName("oauth_client_secret")
            .HasMaxLength(255);

        builder.Property(x => x.GcpProjectId)
            .HasColumnName("gcp_project_id")
            .HasMaxLength(120)
            .HasDefaultValue(AgentConnectionConfig.DefaultGcpProjectId)
            .IsRequired();

        builder.Property(x => x.UserAgentHeader)
            .HasColumnName("user_agent_header")
            .HasMaxLength(120)
            .HasDefaultValue(AgentConnectionConfig.DefaultUserAgentHeader)
            .IsRequired();

        builder.Property(x => x.ConnectionStatus)
            .HasColumnName("connection_status")
            .HasConversion<string>()
            .HasMaxLength(30)
            .IsRequired();

        builder.Property(x => x.LastTestedAtUtc)
            .HasColumnName("last_tested_at_utc");

        builder.Property(x => x.LastErrorMessage)
            .HasColumnName("last_error_message")
            .HasMaxLength(1000);

        builder.Property(x => x.IsActive)
            .HasColumnName("is_active")
            .IsRequired();

        builder.Property(x => x.CreatedAtUtc)
            .HasColumnName("created_at_utc")
            .IsRequired();

        builder.Property(x => x.UpdatedAtUtc)
            .HasColumnName("updated_at_utc");

        builder.HasIndex(x => x.IsActive)
            .HasDatabaseName("ix_agent_connection_configs_single_active")
            .HasFilter("is_active = true")
            .IsUnique();
    }
}

public sealed class OrchestratorDbContext(DbContextOptions<OrchestratorDbContext> options) : DbContext(options)
{
    public DbSet<AgentConnectionConfig> AgentConnectionConfigs => Set<AgentConnectionConfig>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfiguration(new AgentConnectionConfigConfiguration());
        base.OnModelCreating(modelBuilder);
    }
}
