using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kitopia.Desktop.Features.Services.Config;

namespace Kitopia.Desktop.Features.Mcp;

public sealed partial class McpOperationSetting(string operation, string labelKey, McpPermission permission) : ObservableObject
{
    public string Operation { get; } = operation;
    public string LabelKey { get; } = labelKey;
    [ObservableProperty] private McpPermission _permission = permission;
}

public sealed partial class McpSettingsViewModel : ObservableObject
{
    private readonly KitopiaConfig _config;
    private readonly IMcpServer? _server;
    private readonly DispatcherTimer _portTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private bool _commitPortWhenIdle;

    public McpSettingsViewModel(KitopiaConfig config, IMcpServer? server)
    {
        _config = config;
        _server = server;
        _enabled = config.mcpEnabled;
        _port = config.mcpPort.ToString(CultureInfo.InvariantCulture);
        _portTimer.Tick += (_, _) => CommitPort();
        Operations = McpAccess.Operations.Select(pair => new McpOperationSetting(pair.Key, pair.Value,
            McpAccess.PermissionFor(config, pair.Key))).ToArray();
        foreach (var row in Operations)
            row.PropertyChanged += (_, _) =>
            {
                if (row.Permission != McpAccess.PermissionFor(_config, row.Operation))
                    _ = SaveChangesAsync(row);
            };
        RefreshCommand.Execute(null);
    }

    public static McpPermission[] Permissions { get; } = Enum.GetValues<McpPermission>();
    public McpOperationSetting[] Operations { get; }
    [ObservableProperty] private bool _enabled;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingPort), nameof(PortHintKey))]
    private string _port;

    private int? ValidPort => int.TryParse(Port, NumberStyles.None, CultureInfo.InvariantCulture, out var port) &&
                              port is > 0 and <= 65535 ? port : null;
    public bool HasPendingPort => ValidPort != _config.mcpPort;
    public string PortHintKey => ValidPort is null ? "lang.kitopia.mcp.invalid_port" : "lang.kitopia.mcp.pending_port";

    partial void OnEnabledChanged(bool value)
    {
        if (value != _config.mcpEnabled) _ = SaveChangesAsync();
    }

    partial void OnPortChanged(string value)
    {
        _commitPortWhenIdle = false;
        _portTimer.Stop();
        if (ValidPort.HasValue && HasPendingPort) _portTimer.Start();
    }

    partial void OnIsBusyChanged(bool value)
    {
        if (!value && _commitPortWhenIdle) CommitPort();
    }

    internal void CommitPort()
    {
        if (!_portTimer.IsEnabled && !_commitPortWhenIdle) return;
        _portTimer.Stop();
        _commitPortWhenIdle = IsBusy;
        if (!IsBusy && HasPendingPort) _ = SaveChangesAsync();
    }

    public string Endpoint => $"http://127.0.0.1:{_config.mcpPort}/mcp";

    [ObservableProperty] private McpAgent[] _agents = [];
    [ObservableProperty] private string _agentFeedbackKey = string.Empty;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusKey))] private bool _isRunning;
    public string StatusKey => _server is null ? "lang.kitopia.this_feature_is_unavailable_on_this_platform" :
        IsRunning ? "lang.kitopia.mcp.running" : "lang.kitopia.mcp.stopped";
    [ObservableProperty] private string _feedbackKey = string.Empty;
    [ObservableProperty] private string _manualFeedbackKey = string.Empty;
    [ObservableProperty] private string? _error;

    [RelayCommand]
    private async Task RefreshAsync()
    {
        FeedbackKey = string.Empty;
        ManualFeedbackKey = string.Empty;
        AgentFeedbackKey = string.Empty;
        RefreshStatus();
        Agents = await Task.Run(() => McpAgent.Discover(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetEnvironmentVariable));
        if (Agents.Length == 0) AgentFeedbackKey = "lang.kitopia.mcp.no_agents";
    }

    private void RefreshStatus()
    {
        IsRunning = _server?.IsRunning == true;
        OnPropertyChanged(nameof(HasPendingPort));
        var error = _server?.Error;
        if (_config.mcpEnabled && McpAccess.Token.Length == 0)
            FeedbackKey = "lang.kitopia.mcp.token_error";
        Error = !string.IsNullOrEmpty(error) && McpAccess.Token is { Length: > 0 } token
            ? error.Replace(token, "••••", StringComparison.Ordinal)
            : error;
        OnPropertyChanged(nameof(Endpoint));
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
            !Enabled || HasPendingPort))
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

    private async Task SaveChangesAsync(McpOperationSetting? permission = null)
    {
        if (IsBusy || !ReferenceEquals(_config, ConfigManger.Config)) return;
        IsBusy = true;
        var previous = (_config.mcpEnabled, _config.mcpPort, _config.mcpPermissions);
        try
        {
            FeedbackKey = string.Empty;
            if (_server is null || (permission is null && Enabled && (ValidPort is null || McpAccess.Token.Length == 0)))
            {
                // Let the two-way binding finish before restoring the previous selection.
                await Task.Yield();
                if (_server is null) FeedbackKey = "lang.kitopia.this_feature_is_unavailable_on_this_platform";
                else if (ValidPort.HasValue) FeedbackKey = "lang.kitopia.mcp.token_error";
                return;
            }

            if (permission is not null)
            {
                // Requests read this dictionary live; publish the new rule without mutating a reader's snapshot.
                var rules = _config.mcpPermissions is null
                    ? Operations.ToDictionary(row => row.Operation, row => row.Permission, StringComparer.Ordinal)
                    : new Dictionary<string, McpPermission>(_config.mcpPermissions, StringComparer.Ordinal);
                rules[permission.Operation] = permission.Permission;
                _config.mcpPermissions = rules;
            }
            else
            {
                _portTimer.Stop();
                _config.mcpEnabled = Enabled;
                _config.mcpPort = ValidPort ?? previous.mcpPort;
            }

            try { await ConfigManger.SaveAsync(_config.Name); }
            catch (Exception)
            {
                (_config.mcpEnabled, _config.mcpPort, _config.mcpPermissions) = previous;
                FeedbackKey = "lang.kitopia.messages.failed_to_save_the_configuration_recent_changes_may_not_be_written_check_the_logs";
                if (permission is null) Port = previous.mcpPort.ToString(CultureInfo.InvariantCulture);
                return;
            }

            if (permission is not null) return;
            AgentFeedbackKey = string.Empty;
            ManualFeedbackKey = string.Empty;
            if (Enabled || _server.IsRunning) await RestartAsync();
            else RefreshStatus();
        }
        finally
        {
            if (permission is not null) permission.Permission = McpAccess.PermissionFor(_config, permission.Operation);
            else Enabled = _config.mcpEnabled;
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RegenerateAsync()
    {
        if (IsBusy || !ReferenceEquals(_config, ConfigManger.Config) || _server is null) return;
        IsBusy = true;
        try
        {
            try { _config.RegenerateMcpToken(); }
            catch (Exception)
            {
                ManualFeedbackKey = "lang.kitopia.mcp.token_error";
                return;
            }
            FeedbackKey = string.Empty;
            await RestartAsync();
            ManualFeedbackKey = "lang.kitopia.mcp.regenerated";
        }
        finally { IsBusy = false; }
    }

    private async Task RestartAsync()
    {
        try { await _server!.RestartAsync(); }
        catch (Exception) { FeedbackKey = "lang.kitopia.mcp.restart_error"; }
        RefreshStatus();
        if (IsRunning != _config.mcpEnabled || !string.IsNullOrEmpty(Error))
            FeedbackKey = "lang.kitopia.mcp.restart_error";
    }
}
