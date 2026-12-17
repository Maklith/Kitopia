using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kitopia.Desktop.Features.Services.Config;

namespace Kitopia.Desktop.Features.Mcp;

public sealed class McpOperationSetting(string operation, string labelKey, McpPermission permission)
{
    public string Operation { get; } = operation;
    public string LabelKey { get; } = labelKey;
    public McpPermission Permission { get; set; } = permission;
}

public sealed partial class McpSettingsViewModel : ObservableObject
{
    private readonly KitopiaConfig _config;
    private readonly IMcpServer? _server;

    public McpSettingsViewModel(KitopiaConfig config, IMcpServer? server)
    {
        _config = config;
        _server = server;
        Enabled = config.mcpEnabled;
        Port = config.mcpPort.ToString(CultureInfo.InvariantCulture);
        Operations = McpAccess.Operations.Select(pair => new McpOperationSetting(pair.Key, pair.Value,
            McpAccess.PermissionFor(config, pair.Key))).ToArray();
        RefreshCommand.Execute(null);
    }

    public static McpPermission[] Permissions { get; } = Enum.GetValues<McpPermission>();
    public McpOperationSetting[] Operations { get; }
    public bool Enabled { get; set; }
    public string Port { get; set; }
    public string Endpoint => $"http://127.0.0.1:{_config.mcpPort}/mcp";

    [ObservableProperty] private McpAgent[] _agents = [];
    [ObservableProperty] private string _agentFeedbackKey = string.Empty;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusKey = string.Empty;
    [ObservableProperty] private string _feedbackKey = string.Empty;
    [ObservableProperty] private string? _error;

    [RelayCommand]
    private async Task RefreshAsync()
    {
        FeedbackKey = string.Empty;
        AgentFeedbackKey = string.Empty;
        StatusKey = _server switch
        {
            null => "lang.kitopia.this_feature_is_unavailable_on_this_platform",
            { IsRunning: true } => "lang.kitopia.mcp.running",
            _ => "lang.kitopia.mcp.stopped"
        };
        var error = _server?.Error;
        if (_config.mcpEnabled && McpAccess.Token.Length == 0)
            FeedbackKey = "lang.kitopia.mcp.token_error";
        Error = !string.IsNullOrEmpty(error) && McpAccess.Token is { Length: > 0 } token
            ? error.Replace(token, "••••", StringComparison.Ordinal)
            : error;
        OnPropertyChanged(nameof(Endpoint));
        Agents = await Task.Run(() => McpAgent.Discover(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetEnvironmentVariable));
        if (Agents.Length == 0) AgentFeedbackKey = "lang.kitopia.mcp.no_agents";
    }

    [RelayCommand]
    private async Task ToggleAgentAsync(McpAgent agent)
    {
        if (IsBusy || RefreshCommand.IsRunning) return;
        if (agent.IssueKey != null)
        {
            AgentFeedbackKey = agent.IssueKey;
            return;
        }
        var remove = agent.IsConfigured;
        if (!remove && (!ReferenceEquals(_config, ConfigManger.Config) || _server?.IsRunning != true || !McpAccess.Enabled ||
            !Enabled || !int.TryParse(Port, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port != _config.mcpPort))
        {
            AgentFeedbackKey = "lang.kitopia.mcp.agent_start_first";
            return;
        }
        IsBusy = true;
        string feedback;
        try
        {
            var endpoint = remove ? null : Endpoint;
            var token = remove ? null : McpAccess.Token;
            await Task.Run(() => agent.Configure(endpoint, token));
            feedback = remove ? "lang.kitopia.mcp.agent_removed" : "lang.kitopia.mcp.agent_configured";
        }
        catch (InvalidDataException) { feedback = "lang.kitopia.mcp.agent_conflict"; }
        catch (Exception)
        {
            // Parser diagnostics can contain lines from an agent's private configuration.
            feedback = "lang.kitopia.mcp.agent_error";
        }
        finally
        {
            IsBusy = false;
        }
        await RefreshCommand.ExecuteAsync(null);
        AgentFeedbackKey = feedback;
    }

    [RelayCommand]
    private Task ApplyAsync() => UpdateAsync(regenerate: false);

    [RelayCommand]
    private Task RegenerateAsync() => UpdateAsync(regenerate: true);

    private async Task UpdateAsync(bool regenerate)
    {
        if (IsBusy || !ReferenceEquals(_config, ConfigManger.Config)) return;
        if (_server is null)
        {
            FeedbackKey = "lang.kitopia.this_feature_is_unavailable_on_this_platform";
            return;
        }

        IsBusy = true;
        try
        {
            FeedbackKey = string.Empty;
            if (regenerate)
            {
                try { _config.RegenerateMcpToken(); }
                catch (Exception)
                {
                    FeedbackKey = "lang.kitopia.mcp.token_error";
                    return;
                }
            }
            else
            {
                if (!int.TryParse(Port, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
                {
                    FeedbackKey = "lang.kitopia.mcp.invalid_port";
                    return;
                }
                if (Enabled && McpAccess.Token.Length == 0)
                {
                    FeedbackKey = "lang.kitopia.mcp.token_error";
                    return;
                }

                var previous = (_config.mcpEnabled, _config.mcpPort, _config.mcpPermissions);
                _config.mcpEnabled = Enabled;
                _config.mcpPort = port;
                _config.mcpPermissions = Operations.ToDictionary(row => row.Operation, row => row.Permission, StringComparer.Ordinal);
                try { await ConfigManger.SaveAsync(_config.Name); }
                catch (Exception)
                {
                    (_config.mcpEnabled, _config.mcpPort, _config.mcpPermissions) = previous;
                    FeedbackKey = "lang.kitopia.messages.failed_to_save_the_configuration_recent_changes_may_not_be_written_check_the_logs";
                    return;
                }
            }

            try { await _server.RestartAsync(); }
            catch (Exception)
            {
                await RefreshAsync();
                FeedbackKey = "lang.kitopia.mcp.restart_error";
                return;
            }
            await RefreshAsync();
            if (_server.IsRunning != _config.mcpEnabled || !string.IsNullOrEmpty(Error))
                FeedbackKey = "lang.kitopia.mcp.restart_error";
            else
                FeedbackKey = regenerate ? "lang.kitopia.mcp.regenerated" : "lang.kitopia.mcp.applied";
        }
        finally { IsBusy = false; }
    }
}
