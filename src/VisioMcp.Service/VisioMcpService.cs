using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using VisioMcp.ComInterop.Session;
using VisioMcp.Core.Commands.Cell;
using VisioMcp.Core.Commands.Comment;
using VisioMcp.Core.Commands.Container;
using VisioMcp.Core.Commands.DataRecordset;
using VisioMcp.Core.Commands.Design;
using VisioMcp.Core.Commands.DocumentProperty;
using VisioMcp.Core.Commands.Export;
using VisioMcp.Core.Commands.File;
using VisioMcp.Core.Commands.HeaderFooter;
using VisioMcp.Core.Commands.Hyperlink;
using VisioMcp.Core.Commands.Image;
using VisioMcp.Core.Commands.Layer;
using VisioMcp.Core.Commands.Master;
using VisioMcp.Core.Commands.Page;
using VisioMcp.Core.Commands.PrintOptions;
using VisioMcp.Core.Commands.Shape;
using VisioMcp.Core.Commands.ShapeAlign;
using VisioMcp.Core.Commands.Stencil;
using VisioMcp.Core.Commands.Style;
using VisioMcp.Core.Commands.Text;
using VisioMcp.Core.Commands.Validation;
using VisioMcp.Core.Commands.Vba;
using VisioMcp.Core.Commands.Window;
using VisioMcp.Service.Rpc;
using StreamJsonRpc;
using VisioMcp.Generated;

namespace VisioMcp.Service;

/// <summary>
/// The VisioMcp Service. Holds SessionManager and executes Core commands.
/// Runs in-process within the host (MCP Server or CLI), accepting commands via named pipe.
/// The named pipe enables cross-thread communication between the host's request threads
/// and the service's STA thread (required for COM interop).
/// </summary>
public sealed class VisioMcpService : IDisposable
{
    private readonly SessionManager _sessionManager = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly DateTime _startTime = DateTime.UtcNow;
    private string _pipeName = "";
    private TimeSpan? _idleTimeout;
    private DateTime _lastActivityTime = DateTime.UtcNow;
    private bool _disposed;

    // Core command instances
    private readonly FileCommands _fileCommands = new();
    private readonly PageCommands _pageCommands = new();
    private readonly LayerCommands _layerCommands = new();
    private readonly ShapeCommands _shapeCommands = new();
    private readonly ShapeAlignCommands _shapeAlignCommands = new();
    private readonly CellCommands _cellCommands = new();
    private readonly CommentCommands _commentCommands = new();
    private readonly ContainerCommands _containerCommands = new();
    private readonly DataRecordsetCommands _dataRecordsetCommands = new();
    private readonly StencilCommands _stencilCommands = new();
    private readonly TextCommands _textCommands = new();
    private readonly MasterCommands _masterCommands = new();
    private readonly ExportCommands _exportCommands = new();
    private readonly ImageCommands _imageCommands = new();
    private readonly DesignCommands _designCommands = new();
    private readonly VbaCommands _vbaCommands = new();
    private readonly WindowCommands _windowCommands = new();
    private readonly HyperlinkCommands _hyperlinkCommands = new();
    private readonly DocumentPropertyCommands _documentPropertyCommands = new();
    private readonly HeaderFooterCommands _headerFooterCommands = new();
    private readonly PrintOptionsCommands _printOptionsCommands = new();
    private readonly StyleCommands _styleCommands = new();
    private readonly ValidationCommands _validationCommands = new();

    public VisioMcpService()
    {
    }

    public DateTime StartTime => _startTime;
    public int SessionCount => _sessionManager.GetActiveSessions().Count;
    public SessionManager SessionManager => _sessionManager;

    /// <summary>
    /// Runs the service in-process, listening for commands on the named pipe.
    /// This method blocks until shutdown is requested via <see cref="RequestShutdown"/>.
    /// </summary>
    /// <param name="pipeName">The named pipe to listen on.</param>
    /// <param name="idleTimeout">Optional idle timeout. Service shuts down after this duration with no active sessions. Null = no timeout.</param>
    public async Task RunAsync(string pipeName, TimeSpan? idleTimeout = null)
    {
        _pipeName = pipeName;
        _idleTimeout = idleTimeout;
        await RunPipeServerAsync(_shutdownCts.Token);
    }

    public void RequestShutdown() => _shutdownCts.Cancel();

    // Exposed for testing — backoff parameters for pipe server accept loop error recovery
    internal static readonly TimeSpan InitialBackoff = TimeSpan.FromMilliseconds(100);
    internal static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Records client activity to keep the idle timeout monitor alive.
    /// Called by <see cref="Rpc.DaemonRpcTarget"/> on each incoming RPC call.
    /// </summary>
    internal void RecordActivity() => _lastActivityTime = DateTime.UtcNow;

    internal Func<string[], string, Func<ServiceRequest, Task<ServiceResponse>>, CancellationToken, Task<string[]>>? FastCli { get; init; }

    private async Task RunPipeServerAsync(CancellationToken cancellationToken)
    {
        // Use a semaphore to limit concurrent connections (prevents resource exhaustion)
        using var connectionLimit = new SemaphoreSlim(10, 10);

        // Start idle timeout monitor if configured
        if (_idleTimeout.HasValue)
        {
            _ = Task.Run(() => MonitorIdleTimeoutAsync(cancellationToken), cancellationToken);
        }

        var currentBackoff = InitialBackoff;

        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = ServiceSecurity.CreateSecureServer(_pipeName);
                await server.WaitForConnectionAsync(cancellationToken);

                // Success — reset backoff
                currentBackoff = InitialBackoff;

                // Record activity on each connection
                _lastActivityTime = DateTime.UtcNow;

                // Capture server for the task
                var clientServer = server;
                server = null; // Prevent disposal in finally - task owns it now

                // Handle client via StreamJsonRpc — replaces hand-rolled JSON protocol
                // with standard JSON-RPC 2.0 over Content-Length-delimited framing.
                _ = Task.Run(async () =>
                {
                    await connectionLimit.WaitAsync(cancellationToken);
                    try
                    {
                        var rpcTarget = new DaemonRpcTarget(this);
                        using var rpc = new JsonRpc(clientServer, clientServer, rpcTarget)
                        {
                            CancelLocallyInvokedMethodsWhenConnectionIsClosed = true
                        };
                        rpc.StartListening();
                        await rpc.Completion; // Waits until client disconnects
                    }
                    finally
                    {
                        connectionLimit.Release();
                        try { if (clientServer.IsConnected) clientServer.Disconnect(); } catch { }
                        await clientServer.DisposeAsync();
                    }
                }, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                // Backoff to prevent CPU spin when errors repeat (e.g. pipe creation failure).
                // Doubles each iteration: 100ms → 200ms → 400ms → … → 5s cap.
                // Resets to 100ms on next successful connection.
                try { await Task.Delay(currentBackoff, cancellationToken); } catch (OperationCanceledException) { break; }
                currentBackoff = TimeSpan.FromMilliseconds(Math.Min(currentBackoff.TotalMilliseconds * 2, MaxBackoff.TotalMilliseconds));
            }
            finally
            {
                if (server != null)
                {
                    try { if (server.IsConnected) server.Disconnect(); } catch (Exception) { /* Cleanup — disconnect may fail if client already disconnected */ }
                    await server.DisposeAsync();
                }
            }
        }
    }

    private async Task MonitorIdleTimeoutAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);

            var hasSessions = _sessionManager.GetActiveSessions().Count > 0;
            if (hasSessions)
            {
                _lastActivityTime = DateTime.UtcNow;
                continue;
            }

            var idleTime = DateTime.UtcNow - _lastActivityTime;
            if (idleTime >= _idleTimeout!.Value)
            {
                RequestShutdown();
                break;
            }
        }
    }

    /// <summary>
    /// Processes a service request directly (in-process, no pipe).
    /// Used by the MCP Server for direct in-process communication.
    /// </summary>
    public async Task<ServiceResponse> ProcessAsync(ServiceRequest request)
    {
        try
        {
            // Route command
            var parts = request.Command.Split('.', 2);
            var category = parts[0];
            var action = parts.Length > 1 ? parts[1] : "";

            return category switch
            {
                "service" => HandleServiceCommand(action),
                "session" => HandleSessionCommand(action, request),
                "diag" => HandleDiagCommand(action, request),
                "file" => DispatchSessionless(action, request),
                "page" => await DispatchSimpleAsync<PageAction>(action, request,
                    ServiceRegistry.Page.TryParseAction,
                    (a, batch) => ServiceRegistry.Page.DispatchToCore(_pageCommands, a, batch, request.Args)),
                "layer" => await DispatchSimpleAsync<LayerAction>(action, request,
                    ServiceRegistry.Layer.TryParseAction,
                    (a, batch) => ServiceRegistry.Layer.DispatchToCore(_layerCommands, a, batch, request.Args)),
                "shape" => await DispatchSimpleAsync<ShapeAction>(action, request,
                    ServiceRegistry.Shape.TryParseAction,
                    (a, batch) => ServiceRegistry.Shape.DispatchToCore(_shapeCommands, a, batch, request.Args)),
                "cell" => await DispatchSimpleAsync<CellAction>(action, request,
                    ServiceRegistry.Cell.TryParseAction,
                    (a, batch) => ServiceRegistry.Cell.DispatchToCore(_cellCommands, a, batch, request.Args)),
                "comment" => await DispatchSimpleAsync<CommentAction>(action, request,
                    ServiceRegistry.Comment.TryParseAction,
                    (a, batch) => ServiceRegistry.Comment.DispatchToCore(_commentCommands, a, batch, request.Args)),
                "container" => await DispatchSimpleAsync<ContainerAction>(action, request,
                    ServiceRegistry.Container.TryParseAction,
                    (a, batch) => ServiceRegistry.Container.DispatchToCore(_containerCommands, a, batch, request.Args)),
                "datarecordset" => await DispatchSimpleAsync<DataRecordsetAction>(action, request,
                    ServiceRegistry.DataRecordset.TryParseAction,
                    (a, batch) => ServiceRegistry.DataRecordset.DispatchToCore(_dataRecordsetCommands, a, batch, request.Args)),
                "stencil" => await DispatchSimpleAsync<StencilAction>(action, request,
                    ServiceRegistry.Stencil.TryParseAction,
                    (a, batch) => ServiceRegistry.Stencil.DispatchToCore(_stencilCommands, a, batch, request.Args)),
                "text" => await DispatchSimpleAsync<TextAction>(action, request,
                    ServiceRegistry.Text.TryParseAction,
                    (a, batch) => ServiceRegistry.Text.DispatchToCore(_textCommands, a, batch, request.Args)),
                "shapealign" => await DispatchSimpleAsync<ShapealignAction>(action, request,
                    ServiceRegistry.Shapealign.TryParseAction,
                    (a, batch) => ServiceRegistry.Shapealign.DispatchToCore(_shapeAlignCommands, a, batch, request.Args)),
                "master" => await DispatchSimpleAsync<MasterAction>(action, request,
                    ServiceRegistry.Master.TryParseAction,
                    (a, batch) => ServiceRegistry.Master.DispatchToCore(_masterCommands, a, batch, request.Args)),
                "export" => await DispatchSimpleAsync<ExportAction>(action, request,
                    ServiceRegistry.Export.TryParseAction,
                    (a, batch) => ServiceRegistry.Export.DispatchToCore(_exportCommands, a, batch, request.Args)),
                "image" => await DispatchSimpleAsync<ImageAction>(action, request,
                    ServiceRegistry.Image.TryParseAction,
                    (a, batch) => ServiceRegistry.Image.DispatchToCore(_imageCommands, a, batch, request.Args)),
                "design" => await DispatchSimpleAsync<DesignAction>(action, request,
                    ServiceRegistry.Design.TryParseAction,
                    (a, batch) => ServiceRegistry.Design.DispatchToCore(_designCommands, a, batch, request.Args)),
                "vba" => await DispatchSimpleAsync<VbaAction>(action, request,
                    ServiceRegistry.Vba.TryParseAction,
                    (a, batch) => ServiceRegistry.Vba.DispatchToCore(_vbaCommands, a, batch, request.Args)),
                "window" => await DispatchSimpleAsync<WindowAction>(action, request,
                    ServiceRegistry.Window.TryParseAction,
                    (a, batch) => ServiceRegistry.Window.DispatchToCore(_windowCommands, a, batch, request.Args)),
                "hyperlink" => await DispatchSimpleAsync<HyperlinkAction>(action, request,
                    ServiceRegistry.Hyperlink.TryParseAction,
                    (a, batch) => ServiceRegistry.Hyperlink.DispatchToCore(_hyperlinkCommands, a, batch, request.Args)),
                "docproperty" => await DispatchSimpleAsync<DocpropertyAction>(action, request,
                    ServiceRegistry.Docproperty.TryParseAction,
                    (a, batch) => ServiceRegistry.Docproperty.DispatchToCore(_documentPropertyCommands, a, batch, request.Args)),
                "headerfooter" => await DispatchSimpleAsync<HeaderfooterAction>(action, request,
                    ServiceRegistry.Headerfooter.TryParseAction,
                    (a, batch) => ServiceRegistry.Headerfooter.DispatchToCore(_headerFooterCommands, a, batch, request.Args)),
                "printoptions" => await DispatchSimpleAsync<PrintoptionsAction>(action, request,
                    ServiceRegistry.Printoptions.TryParseAction,
                    (a, batch) => ServiceRegistry.Printoptions.DispatchToCore(_printOptionsCommands, a, batch, request.Args)),
                "style" => await DispatchSimpleAsync<StyleAction>(action, request,
                    ServiceRegistry.Style.TryParseAction,
                    (a, batch) => ServiceRegistry.Style.DispatchToCore(_styleCommands, a, batch, request.Args)),
                "validation" => await DispatchSimpleAsync<ValidationAction>(action, request,
                    ServiceRegistry.Validation.TryParseAction,
                    (a, batch) => ServiceRegistry.Validation.DispatchToCore(_validationCommands, a, batch, request.Args)),
                _ => new ServiceResponse { Success = false, ErrorMessage = $"Unknown command category: {category}" }
            };
        }
        catch (Exception ex)
        {
            // Include type name so callers can distinguish exception kinds (GitHub #482, Bug 5)
            return new ServiceResponse { Success = false, ErrorMessage = $"{ex.GetType().Name}: {ex.Message}" };
        }
    }

    // === SERVICE COMMANDS ===

    private ServiceResponse HandleServiceCommand(string action)
    {
        return action switch
        {
            "ping" => new ServiceResponse { Success = true },
            "shutdown" => HandleShutdown(),
            "status" => HandleStatus(),
            _ => new ServiceResponse { Success = false, ErrorMessage = $"Unknown service action: {action}" }
        };
    }

    private ServiceResponse HandleShutdown()
    {
        _shutdownCts.Cancel();
        return new ServiceResponse { Success = true };
    }

    private ServiceResponse HandleStatus()
    {
        var status = new ServiceStatus
        {
            Running = true,
            ProcessId = Environment.ProcessId,
            SessionCount = _sessionManager.GetActiveSessions().Count,
            StartTime = _startTime
        };
        return new ServiceResponse { Success = true, Result = JsonSerializer.Serialize(status, ServiceProtocol.JsonOptions) };
    }

    // === SESSION COMMANDS ===

    // === DIAG COMMANDS ===

    private static ServiceResponse HandleDiagCommand(string action, ServiceRequest request)
    {
        return action switch
        {
            "ping" => new ServiceResponse
            {
                Success = true,
                Result = JsonSerializer.Serialize(new
                {
                    success = true,
                    action = "ping",
                    message = "pong",
                    timestamp = DateTime.UtcNow.ToString("o")
                }, ServiceProtocol.JsonOptions)
            },
            "echo" => HandleDiagEcho(request),
            "validate-params" => HandleDiagValidateParams(request),
            _ => new ServiceResponse { Success = false, ErrorMessage = $"Unknown diag action: {action}" }
        };
    }

    private static ServiceResponse HandleDiagEcho(ServiceRequest request)
    {
        Dictionary<string, JsonElement>? args = null;
        if (!string.IsNullOrEmpty(request.Args))
            args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(request.Args, ServiceProtocol.JsonOptions);

        if (args == null || !args.TryGetValue("message", out var messageEl) || messageEl.ValueKind == JsonValueKind.Null)
        {
            return new ServiceResponse { Success = false, ErrorMessage = "Parameter 'message' is required for echo" };
        }

        var message = messageEl.GetString()!;
        string? tag = null;
        if (args.TryGetValue("tag", out var tagEl) && tagEl.ValueKind != JsonValueKind.Null)
            tag = tagEl.GetString();

        return new ServiceResponse
        {
            Success = true,
            Result = JsonSerializer.Serialize(new
            {
                success = true,
                action = "echo",
                message,
                tag
            }, ServiceProtocol.JsonOptions)
        };
    }

    private static ServiceResponse HandleDiagValidateParams(ServiceRequest request)
    {
        Dictionary<string, JsonElement>? args = null;
        if (!string.IsNullOrEmpty(request.Args))
            args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(request.Args, ServiceProtocol.JsonOptions);

        if (args == null || !args.TryGetValue("name", out var nameEl) || nameEl.ValueKind == JsonValueKind.Null)
        {
            return new ServiceResponse { Success = false, ErrorMessage = "Parameter 'name' is required for validate-params" };
        }

        var count = args.TryGetValue("count", out var countEl) && countEl.ValueKind == JsonValueKind.Number ? countEl.GetInt32() : 0;
        string? label = args.TryGetValue("label", out var labelEl) && labelEl.ValueKind != JsonValueKind.Null ? labelEl.GetString() : null;
        var verbose = args.TryGetValue("verbose", out var verboseEl) && verboseEl.ValueKind != JsonValueKind.Null && verboseEl.GetBoolean();

        return new ServiceResponse
        {
            Success = true,
            Result = JsonSerializer.Serialize(new
            {
                success = true,
                action = "validate-params",
                parameters = new
                {
                    name = nameEl.GetString(),
                    count,
                    label,
                    verbose
                }
            }, ServiceProtocol.JsonOptions)
        };
    }

    // === SESSION COMMANDS ===

    private ServiceResponse HandleSessionCommand(string action, ServiceRequest request)
    {
        return action switch
        {
            "create" => HandleSessionCreate(request),
            "open" => HandleSessionOpen(request),
            "close" => HandleSessionClose(request),
            "save" => HandleSessionSave(request),
            "list" => HandleSessionList(),
            _ => new ServiceResponse { Success = false, ErrorMessage = $"Unknown session action: {action}" }
        };
    }

    private ServiceResponse HandleSessionCreate(ServiceRequest request)
    {
        var args = ServiceRegistry.DeserializeArgs<SessionOpenArgs>(request.Args);
        if (string.IsNullOrWhiteSpace(args?.FilePath))
        {
            return new ServiceResponse { Success = false, ErrorMessage = "filePath is required" };
        }

        var fullPath = Path.GetFullPath(args.FilePath);

        if (File.Exists(fullPath))
        {
            return new ServiceResponse
            {
                Success = false,
                ErrorMessage = $"File already exists: {fullPath}. Use session open to open the existing document."
            };
        }

        var extension = Path.GetExtension(fullPath);
        if (!string.Equals(extension, ".vsdx", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(extension, ".vsdm", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(extension, ".vsd", StringComparison.OrdinalIgnoreCase))
        {
            return new ServiceResponse
            {
                Success = false,
                ErrorMessage = $"Invalid file extension '{extension}'. session create supports .vsdx, .vsdm, and .vsd only."
            };
        }

        try
        {
            // Use the combined create+open which starts PowerPoint only once
            TimeSpan? timeout = args.TimeoutSeconds.HasValue
                ? TimeSpan.FromSeconds(args.TimeoutSeconds.Value)
                : null;
            var sessionId = _sessionManager.CreateSessionForNewFile(
                fullPath,
                show: args.Show,
                operationTimeout: timeout,
                origin: SessionOrigin.CLI,
                pageName: args.PageName,
                pageIndex: args.PageIndex);

            return new ServiceResponse
            {
                Success = true,
                Result = JsonSerializer.Serialize(new
                {
                    success = true,
                    sessionId,
                    filePath = fullPath,
                    documentPath = fullPath,
                    pageName = string.IsNullOrWhiteSpace(args.PageName) ? null : args.PageName.Trim(),
                    pageIndex = args.PageIndex
                }, ServiceProtocol.JsonOptions)
            };
        }
        catch (Exception ex)
        {
            return new ServiceResponse { Success = false, ErrorMessage = $"{ex.GetType().Name}: {ex.Message}" };
        }
    }

    private ServiceResponse HandleSessionOpen(ServiceRequest request)
    {
        var args = ServiceRegistry.DeserializeArgs<SessionOpenArgs>(request.Args);
        if (string.IsNullOrWhiteSpace(args?.FilePath))
        {
            return new ServiceResponse { Success = false, ErrorMessage = "filePath is required" };
        }

        try
        {
            TimeSpan? timeout = args.TimeoutSeconds.HasValue
                ? TimeSpan.FromSeconds(args.TimeoutSeconds.Value)
                : null;
            var fullPath = Path.GetFullPath(args.FilePath);
            var sessionId = _sessionManager.CreateSession(
                fullPath,
                show: args.Show,
                operationTimeout: timeout,
                origin: SessionOrigin.CLI,
                pageName: args.PageName,
                pageIndex: args.PageIndex);
            return new ServiceResponse
            {
                Success = true,
                Result = JsonSerializer.Serialize(new
                {
                    success = true,
                    sessionId,
                    filePath = fullPath,
                    documentPath = fullPath,
                    pageName = string.IsNullOrWhiteSpace(args.PageName) ? null : args.PageName.Trim(),
                    pageIndex = args.PageIndex
                }, ServiceProtocol.JsonOptions)
            };
        }
        catch (Exception ex)
        {
            return new ServiceResponse { Success = false, ErrorMessage = $"{ex.GetType().Name}: {ex.Message}" };
        }
    }

    private ServiceResponse HandleSessionClose(ServiceRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.SessionId))
        {
            return new ServiceResponse { Success = false, ErrorMessage = "sessionId is required" };
        }

        try
        {
            var args = ServiceRegistry.DeserializeArgs<SessionCloseArgs>(request.Args);
            var closed = _sessionManager.CloseSession(request.SessionId, save: args?.Save ?? false);

            return closed
                ? new ServiceResponse { Success = true }
                : new ServiceResponse { Success = false, ErrorMessage = $"Session '{request.SessionId}' not found" };
        }
        catch (Exception ex)
        {
            return new ServiceResponse { Success = false, ErrorMessage = $"{ex.GetType().Name}: {ex.Message}" };
        }
    }

    private ServiceResponse HandleSessionSave(ServiceRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.SessionId))
        {
            return new ServiceResponse { Success = false, ErrorMessage = "sessionId is required" };
        }

        var batch = _sessionManager.GetSession(request.SessionId);
        if (batch == null)
        {
            return new ServiceResponse { Success = false, ErrorMessage = $"Session '{request.SessionId}' not found" };
        }

        // Check if Visio process is still alive before attempting save
        if (!batch.IsVisioProcessAlive())
        {
            _sessionManager.CloseSession(request.SessionId, save: false, force: true);
            return new ServiceResponse
            {
                Success = false,
                ErrorMessage = $"Visio process for session '{request.SessionId}' has died. Session has been closed. Please create a new session."
            };
        }

        batch.Save();
        return new ServiceResponse { Success = true };
    }

    private ServiceResponse HandleSessionList()
    {
        var sessions = _sessionManager.GetActiveSessions()
            .Select(s => new
            {
                sessionId = s.SessionId,
                filePath = s.FilePath,
                documentPath = s.DocumentPath,
                pageName = s.PageName,
                pageIndex = s.PageIndex,
                isVisioVisible = _sessionManager.IsVisioVisible(s.SessionId),
                activeOperations = _sessionManager.GetActiveOperationCount(s.SessionId),
                canClose = _sessionManager.GetActiveOperationCount(s.SessionId) == 0
            })
            .ToList();

        return new ServiceResponse
        {
            Success = true,
            Result = JsonSerializer.Serialize(new { success = true, sessions, count = sessions.Count }, ServiceProtocol.JsonOptions)
        };
    }



    // === GENERATED DISPATCH ===

    // All command routing uses ServiceRegistry.*.DispatchToCore() generated methods.

    // See ServiceRegistry.*.Dispatch.g.cs for the generated code.



    private delegate bool TryParseDelegate<TAction>(string action, out TAction result);



    private static ServiceResponse WrapResult(string? dispatchResult)

    {

        return dispatchResult == null

            ? new ServiceResponse { Success = true }

            : new ServiceResponse { Success = true, Result = dispatchResult };

    }



    private async Task<ServiceResponse> DispatchSimpleAsync<TAction>(

        string actionString, ServiceRequest request,

        TryParseDelegate<TAction> tryParse,

        Func<TAction, IVisioBatch, string?> dispatch) where TAction : struct

    {

        if (!tryParse(actionString, out var action))

            return new ServiceResponse { Success = false, ErrorMessage = $"Unknown action: {actionString}" };



        return await WithSessionAsync(request.SessionId, batch => WrapResult(dispatch(action, batch)));

    }

    /// <summary>
    /// Dispatches a session-less command (no PowerPoint batch required).
    /// Used for [NoSession] categories like file.
    /// </summary>
    private ServiceResponse DispatchSessionless(string actionString, ServiceRequest request)
    {
        if (!ServiceRegistry.File.TryParseAction(actionString, out var action))
            return new ServiceResponse { Success = false, ErrorMessage = $"Unknown action: {actionString}" };

        return WrapResult(ServiceRegistry.File.DispatchToCore(_fileCommands, action, request.Args));
    }

    private Task<ServiceResponse> WithSessionAsync(string? sessionId, Func<IVisioBatch, ServiceResponse> action)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return Task.FromResult(new ServiceResponse { Success = false, ErrorMessage = "sessionId is required" });
        }

        var batch = _sessionManager.GetSession(sessionId);
        if (batch == null)
        {
            return Task.FromResult(new ServiceResponse { Success = false, ErrorMessage = $"Session '{sessionId}' not found" });
        }

        // Check if Visio process is still alive before attempting operation
        if (!batch.IsVisioProcessAlive())
        {
            // PowerPoint died - clean up the dead session
            _sessionManager.CloseSession(sessionId, save: false, force: true);
            return Task.FromResult(new ServiceResponse
            {
                Success = false,
                ErrorMessage = $"Visio process for session '{sessionId}' has died. Session has been closed. Please create a new session."
            });
        }

        try
        {
            var response = action(batch);
            return Task.FromResult(response);
        }
        catch (TimeoutException ex)
        {
            // Operation timed out — Visio COM call is hung.
            // Force-close the session to trigger the force-kill path in VisioBatch.Dispose().
            _sessionManager.CloseSession(sessionId, save: false, force: true);
            return Task.FromResult(new ServiceResponse
            {
                Success = false,
                ErrorMessage = $"Visio operation timed out and the session has been closed: {ex.Message} " +
                               "Please reopen the file with a new session."
            });
        }
        catch (OperationCanceledException)
        {
            // Caller cancelled while a COM operation may still be running on the STA thread.
            _sessionManager.CloseSession(sessionId, save: false, force: true);
            return Task.FromResult(new ServiceResponse
            {
                Success = false,
                ErrorMessage = $"Operation was cancelled and the session has been closed. " +
                               "The Visio COM thread may have been unresponsive. " +
                               "Please reopen the file with a new session."
            });
        }
        catch (COMException ex) when (
            ex.HResult == ResiliencePipelines.RPC_S_SERVER_UNAVAILABLE ||
            ex.HResult == ResiliencePipelines.RPC_E_CALL_FAILED)
        {
            // Visio process died during the operation — clean up the dead session
            _sessionManager.CloseSession(sessionId, save: false, force: true);
            return Task.FromResult(new ServiceResponse
            {
                Success = false,
                ErrorMessage = $"Visio process for session '{sessionId}' has died. " +
                               "Session has been cleaned up. Please reopen the file with a new session."
            });
        }
        catch (InvalidOperationException ex) when (
            ex.Message.Contains("no longer running", StringComparison.OrdinalIgnoreCase))
        {
            // Visio process detected as dead before COM call (VisioBatch pre-check)
            _sessionManager.CloseSession(sessionId, save: false, force: true);
            return Task.FromResult(new ServiceResponse
            {
                Success = false,
                ErrorMessage = $"Visio process for session '{sessionId}' is no longer running. " +
                               "Session has been cleaned up. Please reopen the file with a new session."
            });
        }
        catch (Exception ex)
        {
            return Task.FromResult(new ServiceResponse { Success = false, ErrorMessage = $"{ex.GetType().Name}: {ex.Message}" });
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _shutdownCts.Cancel();
        _sessionManager.Dispose();
        _shutdownCts.Dispose();
    }
}

// === ARGUMENT TYPES (Session only - all other args are now generated in ServiceRegistry) ===

// Session
public sealed class SessionOpenArgs
{
    public string? FilePath { get; set; }
    public string? PageName { get; set; }
    public int? PageIndex { get; set; }
    public bool Show { get; set; }
    public int? TimeoutSeconds { get; set; }
}
public sealed class SessionCloseArgs { public bool Save { get; set; } }
