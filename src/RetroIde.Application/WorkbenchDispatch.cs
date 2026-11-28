using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using RetroIde.Application.Git;
using RetroIde.Application.Workspaces;
using RetroIde.Application.Localization;
using RetroIde.Application.LanguageServers;
using RetroIde.Application.Emulators;

namespace RetroIde.Application;

/// <summary>Scope and revocable capabilities for one authenticated attachment or workbench view.</summary>
/// <remarks>TEST-RETRO-015#ac-test-mcp-scope</remarks>
public sealed class ActorGrant(string actor, Guid workspaceId, Guid viewKey, bool canMutate)
{
    private readonly Lock _gate = new();
    private bool _revoked;
    private CancellationTokenSource? _revocation;

    /// <summary>Identifies the actor without exposing credentials.</summary>
    public string Actor { get; } = actor;

    /// <summary>Identifies the granted workspace.</summary>
    public Guid WorkspaceId { get; } = workspaceId;

    /// <summary>Identifies the selected live registration.</summary>
    public Guid ViewKey { get; } = viewKey;

    /// <summary>Indicates whether the grant remains usable.</summary>
    public bool IsActive
    {
        get { lock (_gate) return !_revoked; }
    }

    /// <summary>Invalidates the grant, including requests already waiting for the UI dispatcher.</summary>
    public void Revoke()
    {
        CancellationTokenSource? revocation;
        lock (_gate)
        {
            if (_revoked)
                return;
            _revoked = true;
            revocation = _revocation;
            _revocation = null;
        }
        revocation?.Cancel();
    }

    internal CancellationToken RevocationToken
    {
        get
        {
            lock (_gate)
                return _revoked ? new CancellationToken(canceled: true) : (_revocation ??= new()).Token;
        }
    }

    internal OperationResult Authorize(Guid operationId, bool mutation, Func<OperationResult> execute)
    {
        lock (_gate)
        {
            if (_revoked)
                return OperationResult.Failure(operationId, "unauthorized", "The attachment has been revoked.");
            if (mutation && !canMutate)
                return OperationResult.Failure(operationId, "forbidden", "This attachment grants read access only.");
            return execute();
        }
    }
}

/// <summary>Common response envelope for UI and MCP workbench operations.</summary>
/// <remarks>TEST-RETRO-007#ac-test-cqrs-unit-of-work</remarks>
public sealed record OperationResult(Guid OperationId, string Code, string Summary, JsonElement? Context = null)
{
    /// <summary>Gets the detached data returned by a feature, when applicable.</summary>
    public JsonElement? Data { get; init; }

    /// <summary>Creates a structured rejection without view context.</summary>
    public static OperationResult Failure(Guid operationId, string code, string summary) => new(operationId, code, summary);
}

/// <summary>Arguments for the current context query.</summary>
/// <remarks>TEST-RETRO-015#ac-test-mcp-viewmodel-context</remarks>
public sealed record GetContextInput;

/// <summary>Arguments for focusing a tool.</summary>
/// <remarks>TEST-RETRO-007#ac-test-cqrs-unit-of-work</remarks>
public sealed record FocusToolInput(string ToolId);

/// <summary>A live registration resolved on the workbench dispatcher.</summary>
/// <remarks>TEST-RETRO-015#ac-test-mcp-viewmodel-context</remarks>
public interface IWorkbenchRegistration
{
    /// <summary>Gets the current registration identity and revision.</summary>
    WorkbenchAddress Address { get; }

    /// <summary>Gets the source of the explicitly marked context properties.</summary>
    object ContextSource { get; }

    /// <summary>Focuses an eligible tool in the live layout.</summary>
    bool TryFocus(string toolId);
}

/// <summary>Typed execution entry point shared by the view controller and MCP.</summary>
/// <remarks>TEST-RETRO-007#ac-test-cqrs-unit-of-work; TEST-RETRO-015#ac-test-mcp-same-instance</remarks>
public interface IWorkbenchDispatcher
{
    /// <summary>Runs one registered operation in its captured scope.</summary>
    Task<OperationResult> DispatchAsync<TInput>(Feature<TInput> feature, TInput input, WorkbenchAddress? context,
        ActorGrant actor, Guid operationId, CancellationToken cancellationToken) where TInput : class;
}

/// <summary>Tool description derived from a typed feature registration.</summary>
/// <remarks>TEST-RETRO-015#ac-test-mcp-inventory</remarks>
public sealed record FeatureDescription(JsonElement InputSchema, JsonElement OutputSchema);

/// <summary>Identifies a supported IDE operation and its MCP representation.</summary>
/// <remarks>TEST-RETRO-015#ac-test-mcp-inventory</remarks>
public abstract class FeatureRegistration
{
    private protected FeatureRegistration(string id, string toolName, string description, bool mutation)
    {
        Id = id;
        ToolName = toolName;
        Description = description;
        IsMutation = mutation;
    }

    /// <summary>Gets the stable application feature ID.</summary>
    public string Id { get; }

    /// <summary>Gets the published MCP tool name.</summary>
    public string ToolName { get; }

    /// <summary>Gets the discovery description.</summary>
    public string Description { get; }

    /// <summary>Indicates that the registration needs mutation permission and captured context.</summary>
    public bool IsMutation { get; }

    internal abstract JsonObject InputSchema { get; }
    internal abstract Type? DataType { get; }
    internal virtual bool SupportsBackground => false;

    /// <summary>Adapts wire arguments to the registered typed operation.</summary>
    public abstract Task<OperationResult> InvokeAsync(IWorkbenchDispatcher dispatcher, ViewContextContract contract,
        IDictionary<string, JsonElement>? arguments, ActorGrant actor, Guid operationId, CancellationToken cancellationToken);
}

/// <summary>Pairs one typed input with its scoped handler.</summary>
/// <remarks>TEST-RETRO-015#ac-test-mcp-inventory</remarks>
public sealed class Feature<TInput> : FeatureRegistration where TInput : class
{
    private readonly Func<TInput, IWorkbenchRegistration, ActorGrant, FeatureOutcome>? _handler;
    internal Func<TInput, IWorkbenchRegistration, ActorGrant, Guid, CancellationToken, Task<FeatureOutcome>>? PrepareAsync { get; }

    internal Feature(string id, string toolName, string description, bool mutation,
        Func<TInput, IWorkbenchRegistration, FeatureOutcome> handler, Type? dataType = null)
        : this(id, toolName, description, mutation, (input, view, _) => handler(input, view), dataType)
    {
    }

    internal Feature(string id, string toolName, string description, bool mutation,
        Func<TInput, IWorkbenchRegistration, ActorGrant, FeatureOutcome> handler, Type? dataType = null)
        : base(id, toolName, description, mutation)
    {
        _handler = handler;
        DataType = dataType;
    }

    internal Feature(string id, string toolName, string description,
        Func<TInput, IWorkbenchRegistration, CancellationToken, Task<FeatureOutcome>> prepareAsync, Type dataType, bool mutation = false)
        : this(id, toolName, description, prepareAsync, dataType, mutation, background: false)
    {
    }

    internal Feature(string id, string toolName, string description,
        Func<TInput, IWorkbenchRegistration, CancellationToken, Task<FeatureOutcome>> prepareAsync, Type dataType, bool mutation, bool background)
        : this(id, toolName, description, (input, view, _, _, token) => prepareAsync(input, view, token), dataType, mutation, background)
    {
    }

    internal Feature(string id, string toolName, string description,
        Func<TInput, IWorkbenchRegistration, ActorGrant, Guid, CancellationToken, Task<FeatureOutcome>> prepareAsync,
        Type dataType, bool mutation, bool background)
        : base(id, toolName, description, mutation)
    {
        PrepareAsync = prepareAsync;
        DataType = dataType;
        SupportsBackground = background;
    }

    internal override JsonObject InputSchema => WireJson.Options.GetJsonSchemaAsNode(typeof(TInput), FeatureRegistry.RequiredRoot).AsObject();
    internal override Type? DataType { get; }
    internal override bool SupportsBackground { get; }

    internal FeatureOutcome Execute(TInput input, IWorkbenchRegistration view, ActorGrant actor) =>
        (_handler ?? throw new InvalidOperationException("Use async dispatch for this feature."))(input, view, actor);

    /// <inheritdoc />
    public override Task<OperationResult> InvokeAsync(IWorkbenchDispatcher dispatcher, ViewContextContract contract,
        IDictionary<string, JsonElement>? arguments, ActorGrant actor, Guid operationId, CancellationToken cancellationToken)
    {
        WorkbenchAddress? address = null;
        var background = false;
        var inputJson = new JsonObject();
        if (arguments is not null)
        {
            foreach (var (name, value) in arguments)
            {
                if (IsMutation && string.Equals(name, "context", StringComparison.Ordinal))
                {
                    if (!contract.TryRead(value, out address))
                        return Invalid();
                }
                else if (SupportsBackground && string.Equals(name, "background", StringComparison.Ordinal))
                {
                    if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return Invalid();
                    background = value.GetBoolean();
                }
                else
                {
                    inputJson[name] = JsonNode.Parse(value.GetRawText());
                }
            }
        }

        if (IsMutation && address is null)
            return Invalid();

        TInput? input;
        try { input = inputJson.Deserialize<TInput>(WireJson.Options); }
        catch (JsonException) { return Invalid(); }

        if (input is null)
            return Invalid();
        if (!background)
            return dispatcher.DispatchAsync(this, input, address, actor, operationId, cancellationToken);
        return dispatcher is ITrackedWorkbenchDispatcher tracked
            ? tracked.StartBackgroundAsync(this, input, address, actor, operationId, cancellationToken)
            : Task.FromResult(OperationResult.Failure(operationId, "background_unavailable", "This workbench cannot start background operations."));

        Task<OperationResult> Invalid() =>
            Task.FromResult(OperationResult.Failure(operationId, "invalid_arguments", "The arguments do not match the tool schema."));
    }
}

/// <summary>Single inventory of the supported workbench queries and commands.</summary>
/// <remarks>TEST-RETRO-015#ac-test-mcp-inventory</remarks>
public sealed class FeatureRegistry
{
    internal const string FocusToolId = "workbench.view.focus";

    internal static JsonSchemaExporterOptions RequiredRoot { get; } = new() { TreatNullObliviousAsNonNullable = true };

    /// <summary>Registers the workbench handlers against the live ViewModel contract.</summary>
    public FeatureRegistry(ViewContextContract context)
        : this(context, documentContext: null)
    {
    }

    /// <summary>Registers the common workbench, workspace and scoped Git operations.</summary>
    /// <remarks>2026-11-26 · TEST-RETRO-015#ac-test-mcp-inventory. Use one discovery list for Git and the other workbench features.</remarks>
    internal FeatureRegistry(ViewContextContract context, ViewContextContract? documentContext,
        Func<DocumentSaveSnapshot, CancellationToken, Task<PreparedDocumentSave>>? stageSave = null)
    {
        DocumentContextContract = documentContext;
        Context = context;
        GetContext = new("workbench.context.read", "workbench_get_context", "Read the selected workbench's live public context.", false,
            static (_, _) => new("ok", "Workbench context read."));
        FocusTool = new(FocusToolId, "workbench_focus_tool", "Focus a tool pane using the current workbench context.", true,
            static (input, view) => view.TryFocus(input.ToolId)
                ? new("ok", "Tool focused.")
                : new("tool_unavailable", "The selected tool cannot be focused."));
        Explorer = new ExplorerFeatures(stageSave);
        Documents = new DocumentFeatures();
        Localization = new LocalizationFeatures();
        Git = new GitFeatures();
        Terminals = new Terminals.TerminalFeatures();
        Language = new LanguageServerFeatures();
        Emulators = new EmulatorFeatures();
        Projects = new ProjectBuildFeatures();
        var operations = new WorkbenchOperationFeatures();
        Features = ImmutableArray.Create<FeatureRegistration>(GetContext, FocusTool, operations.Status, operations.Result, operations.Cancel,
            Explorer.OpenRoot, Explorer.ReadRoots,
            Explorer.ReadChildren, Explorer.SetExpansion, Explorer.SelectEntry, Explorer.OpenEntry, Explorer.RevealEntry,
            Explorer.SaveDocument, Documents.GetContext, Documents.Find, Documents.Replace, Documents.Close,
            Documents.Edit, Documents.Undo, Documents.Redo, Localization.GetLanguage, Localization.SetLanguage,
            Language.Configure, Language.List, Language.Restart, Language.Stop, Language.Remove, Language.Output,
            Language.ListServerEdits, Language.ApplyServerEdit, Language.DeclineServerEdit,
            Language.Complete, Language.PreviewCompletion, Language.Symbols, Language.Diagnostics, Language.Capabilities, Language.Problems,
            Language.Hover, Language.SignatureHelp, Language.Definition, Language.Declaration, Language.TypeDefinition,
            Language.Implementation, Language.References, Language.OpenLocation,
            Language.Format, Language.Rename, Language.CodeActions, Language.PreviewAction, Language.ApplyEdit,
            Git.Discover, Git.Select, Git.Status, Git.Initialize, Git.Clone, Git.Diff, Git.OpenDiff, Git.CloseDiff,
            Git.Blame, Git.OpenBlame, Git.CloseBlame,
            Git.InspectTag, Git.CreateTag, Git.DeleteTag,
            Git.ListWorktrees, Git.AddWorktree, Git.OpenWorktree, Git.LockWorktree, Git.UnlockWorktree, Git.RemoveWorktree,
            Git.ListSubmodules, Git.InitSubmodule, Git.UpdateSubmodule, Git.SyncSubmodule,
            Git.LfsStatus, Git.FetchLfs, Git.CheckoutLfs, Git.PullLfs,
            Terminals.Open, Terminals.List, Terminals.Read, Terminals.Write, Terminals.Resize, Terminals.Close,
            Git.Stage, Git.Unstage, Git.StageHunks, Git.UnstageHunks, Git.CommitState, Git.Commit, Git.Amend,
            Git.Refs, Git.History, Git.CommitDetails, Git.OpenHistory, Git.CloseHistory, Git.CreateBranch, Git.SwitchBranch, Git.RenameBranch, Git.DeleteBranch,
            Git.Remotes, Git.AddRemote, Git.SetRemoteUrl, Git.RenameRemote, Git.RemoveRemote, Git.Fetch, Git.SetUpstream, Git.Push, Git.Pull,
            Git.Operation, Git.ContinueOperation, Git.AbortOperation, Git.SkipOperation, Git.StartOperation,
            Git.ReviewReset, Git.Reset, Git.ListStashes, Git.InspectStash, Git.CreateStash, Git.ApplyStash, Git.PopStash, Git.DropStash,
            Git.ExportPatch, Git.ReviewPatch, Git.ApplyPatch,
            Emulators.List, Emulators.Configure, Emulators.Refresh, Emulators.Remove,
            Emulators.Inventory, Emulators.Install, Emulators.Update, Emulators.RemoveBundle,
            Emulators.Selection, Emulators.Select, Emulators.Rollback, Emulators.ListPresets, Emulators.UsePreset,
            Projects.Build, Projects.StartDebugging, Projects.Reattach, Projects.DebugSessions, Projects.UnconfirmedLaunches);
    }

    internal ExplorerFeatures Explorer { get; }
    internal DocumentFeatures Documents { get; }
    internal LocalizationFeatures Localization { get; }
    /// <summary>Gets the Git operations used by the shared controller and MCP registry.</summary>
    internal GitFeatures Git { get; }
    internal Terminals.TerminalFeatures Terminals { get; }
    internal LanguageServerFeatures Language { get; }
    internal EmulatorFeatures Emulators { get; }
    internal ProjectBuildFeatures Projects { get; }
    internal ViewContextContract? DocumentContextContract { get; }

    /// <summary>Gets the public workbench context contract shared by its tools.</summary>
    public ViewContextContract Context { get; }

    /// <summary>Gets the context query.</summary>
    public Feature<GetContextInput> GetContext { get; }

    /// <summary>Gets the focus command.</summary>
    public Feature<FocusToolInput> FocusTool { get; }

    /// <summary>Gets all registered operations.</summary>
    public IReadOnlyList<FeatureRegistration> Features { get; }

    /// <summary>Generates the operation's discoverable argument and result schemas.</summary>
    public FeatureDescription Describe(FeatureRegistration feature)
    {
        var input = feature.InputSchema;
        ProjectDocumentMember(input);
        if (feature.SupportsBackground)
            input["properties"]!.AsObject().Add("background", new JsonObject
            {
                ["type"] = "boolean",
                ["default"] = false,
                ["description"] = "Return an operation handle immediately after admission.",
            });
        if (feature.IsMutation)
        {
            input["properties"]!.AsObject().Add("context", JsonNode.Parse(Context.Schema.GetRawText()));
            input["required"]!.AsArray().Add("context");
        }

        var output = WireJson.Options.GetJsonSchemaAsNode(typeof(OperationResult), RequiredRoot).AsObject();
        var properties = output["properties"]!.AsObject();
        properties["context"] = JsonNode.Parse(Context.Schema.GetRawText());
        if (feature.DataType is { } type)
            properties["data"] = feature.SupportsBackground
                ? new JsonObject { ["anyOf"] = new JsonArray(DescribeData(type), DescribeData(typeof(WorkbenchOperationStatus))) }
                : DescribeData(type);
        else
            properties.Remove("data");
        return new FeatureDescription(JsonSerializer.SerializeToElement(input), JsonSerializer.SerializeToElement(output));
    }

    private JsonNode DescribeData(Type type)
    {
        if (type == typeof(DocumentContext) && DocumentContextContract is { } contract)
            return JsonNode.Parse(contract.Schema.GetRawText())!;

        var schema = WireJson.Options.GetJsonSchemaAsNode(type, RequiredRoot);
        if (schema is JsonObject envelope)
            ProjectDocumentMember(envelope);
        return schema;
    }

    private void ProjectDocumentMember(JsonObject schema)
    {
        if (DocumentContextContract is { } contract && schema["properties"] is JsonObject properties && properties.ContainsKey("document"))
            properties["document"] = JsonNode.Parse(contract.Schema.GetRawText());
    }
}

/// <summary>Serializes authorization, live context validation, handler execution, and result capture on the UI thread.</summary>
/// <remarks>TEST-RETRO-007#ac-test-cqrs-unit-of-work; TEST-RETRO-015#ac-test-mcp-scope</remarks>
public sealed class WorkbenchUnitOfWork(ViewContextContract contract, Func<Guid, IWorkbenchRegistration?> resolve)
{
    /// <summary>Executes one synchronous feature in the authorized registration.</summary>
    public OperationResult Execute<TInput>(Feature<TInput> feature, TInput input, WorkbenchAddress? captured,
        ActorGrant actor, Guid operationId, CancellationToken cancellationToken) where TInput : class
    {
        return actor.Authorize(operationId, feature.IsMutation, () =>
        {
            var failure = Validate(captured, actor, feature.IsMutation, operationId, cancellationToken, out var view);
            return failure ?? Complete(operationId, view!, feature.Execute(input, view!, actor));
        });
    }

    internal OperationResult StartBackground(FeatureRegistration feature, WorkbenchAddress? captured, ActorGrant actor,
        Guid operationId, CancellationToken requestToken, Func<CancellationToken, Task<OperationResult>> execute)
    {
        return actor.Authorize(operationId, feature.IsMutation, () =>
        {
            var failure = Validate(captured, actor, feature.IsMutation, operationId, requestToken, out var view);
            if (failure is not null)
                return failure;
            if (!feature.SupportsBackground || view is not IWorkbenchOperationRegistration registration)
                return OperationResult.Failure(operationId, "background_unavailable", "This operation cannot run in the background.");
            return Complete(operationId, view, registration.Operations.Start(operationId, feature.ToolName, actor, execute));
        });
    }

    internal async Task<OperationResult> ExecuteAsync<TInput>(Feature<TInput> feature, TInput input, WorkbenchAddress? captured,
        ActorGrant actor, Guid operationId, CancellationToken cancellationToken) where TInput : class
    {
        if (feature.PrepareAsync is not { } prepare)
            return Execute(feature, input, captured, actor, operationId, cancellationToken);

        // Preparation can do I/O. Apply any modeled change only after revalidating
        // the grant and registration on the caller's dispatcher.
        Task<FeatureOutcome>? pending = null;
        IWorkbenchRegistration? origin = null;
        var prepared = actor.Authorize(operationId, feature.IsMutation, () =>
        {
            var failure = Validate(captured, actor, feature.IsMutation, operationId, cancellationToken, out origin);
            if (failure is not null)
                return failure;
            pending = prepare(input, origin!, actor, operationId, cancellationToken);
            return new OperationResult(operationId, "prepared", "");
        });
        if (pending is null)
            return prepared;

        FeatureOutcome outcome;
        try { outcome = await pending.ConfigureAwait(true); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return OperationResult.Failure(operationId, "cancelled", "The operation was cancelled.");
        }
        using var preparedResource = outcome.PreparedResource;
        Task<FeatureOutcome>? authorizedOperation = null;
        JsonElement? grantedContext = null;
        var dispatched = actor.Authorize(operationId, feature.IsMutation, () =>
        {
            var failure = Validate(captured, actor, feature.IsMutation, operationId, cancellationToken, out var current,
                compareRevision: !outcome.KeepCapturedTarget);
            if (failure is not null)
                return failure;
            if (!ReferenceEquals(origin, current))
                return OperationResult.Failure(operationId, "view_closed", "The originating registration is no longer live.");

            var committed = outcome.Commit?.Invoke(current!) ?? outcome;
            if (committed.ExecuteAuthorizedAsync is { } execute)
            {
                grantedContext = contract.Capture(current!.ContextSource);
                authorizedOperation = execute(cancellationToken);
                return new OperationResult(operationId, "authorized", "");
            }
            return Complete(operationId, current!, committed);
        });
        if (authorizedOperation is null)
            return dispatched;

        // Authorization was checked before the external mutation started. Report its actual outcome
        // even if focus or selection changes while Git finishes.
        try
        {
            var completed = await authorizedOperation.ConfigureAwait(true);
            return Complete(operationId, grantedContext, completed);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return OperationResult.Failure(operationId, "cancelled", "The operation was cancelled.");
        }
    }

    private OperationResult? Validate(WorkbenchAddress? captured, ActorGrant actor, bool mutation, Guid operationId,
        CancellationToken cancellationToken, out IWorkbenchRegistration? view, bool compareRevision = true)
    {
        view = null;
        if (cancellationToken.IsCancellationRequested)
            return Reject("cancelled", "The operation was cancelled.");
        if (captured is not null && captured.WorkspaceId != actor.WorkspaceId)
            return Reject("workspace_mismatch", "The context belongs to a different workspace.");

        view = resolve(captured?.ViewKey ?? actor.ViewKey);
        if (view is null)
            return Reject("view_closed", "The workbench registration is no longer live.");

        var current = view.Address;
        if (current.WorkspaceId != actor.WorkspaceId || current.ViewKey != actor.ViewKey)
            return Reject("view_mismatch", "The registration is outside the attachment scope.");
        if (mutation && captured is null)
            return Reject("invalid_arguments", "A captured workbench context is required.");
        if (compareRevision && captured is not null && captured.WorkbenchRevision != current.WorkbenchRevision)
            return Reject("stale_revision", "The workbench changed. Read its current context and retry.");
        if (compareRevision && captured is not null && !string.Equals(captured.ActiveToolId, current.ActiveToolId, StringComparison.Ordinal))
            return Reject("context_mismatch", "The captured tool selection differs from the workbench.");
        return null;

        OperationResult Reject(string code, string summary) => OperationResult.Failure(operationId, code, summary);
    }

    private OperationResult Complete(Guid operationId, IWorkbenchRegistration view, FeatureOutcome outcome) =>
        Complete(operationId, string.Equals(outcome.Code, "ok", StringComparison.Ordinal) ? contract.Capture(view.ContextSource) : null, outcome);

    private static OperationResult Complete(Guid operationId, JsonElement? context, FeatureOutcome outcome) =>
        new(operationId, outcome.Code, outcome.Summary, string.Equals(outcome.Code, "ok", StringComparison.Ordinal) ? context : null)
        {
            Data = outcome.Data,
        };
}
