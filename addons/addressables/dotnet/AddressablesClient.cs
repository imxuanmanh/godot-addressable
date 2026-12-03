using System;
using System.Threading;
using System.Threading.Tasks;
using Godot;

namespace GodotAddressables;

/// <summary>Main-thread C# facade for the addon's GDScript runtime.</summary>
/// <remarks>The client owns the service Node; callers own handles and instances. Prefer ShutdownAsync before removing the parent.</remarks>
public sealed class AddressablesClient : IDisposable
{
    private readonly Node _runtime;
    private bool _disposed;

    /// <summary>Retain the configured runtime Node created by <see cref="Create"/>.</summary>
    private AddressablesClient(Node runtime) => _runtime = runtime;

    /// <summary>Create a child runtime Node and configure a catalog snapshot.</summary>
    /// <param name="parent">Live scene-tree owner that outlives its acquired assets.</param>
    /// <param name="catalog">A valid schema-v1 catalog dictionary.</param>
    /// <param name="contentRoot">Local PCK directory or direct HTTPS content-directory URL.</param>
    /// <param name="useSourceAssets">Skip PCK preparation for development; catalog lookup is still required.</param>
    /// <param name="allowLocalhostHttp">Permit HTTP loopback URLs for tests only.</param>
    /// <returns>A client that owns the configured child runtime Node.</returns>
    /// <exception cref="InvalidOperationException">Catalog validation or configuration failed.</exception>
    public static AddressablesClient Create(Node parent, Godot.Collections.Dictionary catalog,
        string contentRoot = "", bool useSourceAssets = false, bool allowLocalhostHttp = false)
    {
        var script = GD.Load<GDScript>("res://addons/addressables/runtime/addressables.gd");
        var runtime = (Node)script.New().AsGodotObject();
        parent.AddChild(runtime);
        var issue = runtime.Call("configure", catalog, contentRoot, useSourceAssets, allowLocalhostHttp).AsString();
        if (issue.Length != 0)
        {
            runtime.Free();
            throw new InvalidOperationException(issue);
        }
        return new AddressablesClient(runtime);
    }

    /// <summary>Acquire a separate token from an Inspector-assigned AddressableReference.</summary>
    /// <typeparam name="T">Expected Resource type, checked again by the C# result cast.</typeparam>
    /// <param name="reference">Lightweight GDScript AddressableReference resource, not the target asset.</param>
    /// <param name="expectedType">Optional native type override; otherwise inferred from T.</param>
    /// <returns>A new ownership token to dispose after its consumer finishes.</returns>
    /// <exception cref="ObjectDisposedException">The client has been disposed or shutdown has started.</exception>
    public AssetHandle<T> Load<T>(Resource reference, string? expectedType = null) where T : Resource
        => Acquire<T>(reference, expectedType);

    /// <summary>Acquire a catalog key; strings do not bypass the catalog as URLs or file paths.</summary>
    /// <typeparam name="T">Expected Resource type, checked again by the C# result cast.</typeparam>
    /// <param name="key">Exact identity recorded in the configured catalog.</param>
    /// <param name="expectedType">Optional native type override; otherwise inferred from T.</param>
    /// <returns>A new ownership token; unknown keys fail when awaiting its result.</returns>
    /// <exception cref="ObjectDisposedException">The client has been disposed or shutdown has started.</exception>
    public AssetHandle<T> Load<T>(string key, string? expectedType = null) where T : Resource
        => Acquire<T>(key, expectedType);

    /// <summary>Acquire a runtime token using a native type hint; script-defined types are checked by the C# result cast.</summary>
    private AssetHandle<T> Acquire<T>(Variant reference, string? expectedType) where T : Resource
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var handle = _runtime.Call("load_asset", reference, NativeType<T>(expectedType)).AsGodotObject();
        return new AssetHandle<T>(handle, _runtime.GetTree());
    }

    internal static string NativeType<T>(string? expectedType) where T : Resource
        => expectedType ?? (ClassDB.ClassExists(typeof(T).Name) ? typeof(T).Name : "Resource");

    /// <summary>Create a group of acquisitions to dispose when its feature finishes.</summary>
    public AssetScope CreateScope()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new AssetScope(_runtime.Call("create_scope").AsGodotObject(), _runtime.GetTree());
    }

    /// <summary>Return missing dependency bytes, or -1 for an unknown key. May block while hashing cache.</summary>
    public long GetDownloadSize(Godot.Collections.Array references)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _runtime.Call("get_download_size", references).AsInt64();
    }

    /// <summary>Return missing dependency bytes while hashing off-thread; -1 on an unknown key or closure.</summary>
    public async Task<long> GetDownloadSizeAsync(Godot.Collections.Array references)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return (await CallAsync(_runtime, "get_download_size_async", _runtime.GetTree(), references)).AsInt64();
    }

    /// <summary>Cache and verify dependencies without mounting or acquiring Resources; return an empty string or the first error.</summary>
    /// <remarks>Close or ShutdownAsync cancels the shared store; there is no per-call cancellation token.</remarks>
    public async Task<string> DownloadDependenciesAsync(Godot.Collections.Array references)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return (await CallAsync(_runtime, "download_dependencies", _runtime.GetTree(), references)).AsString();
    }

    /// <summary>Return registry counters; these do not measure all surviving tokens or asset memory.</summary>
    public Godot.Collections.Dictionary DebugSnapshot()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _runtime.Call("debug_snapshot").AsGodotDictionary();
    }

    /// <summary>Cumulative engine resource requests started by this service.</summary>
    public long ThreadedRequests => DebugSnapshot()["threaded_requests"].AsInt64();

    /// <summary>Invalidate results and cancel the store without draining work or freeing the service Node.</summary>
    public void Close()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _runtime.Call("close");
    }

    // GDScript coroutines cannot be awaited through Call; the bridge retains their completion/result.
    internal static async Task<Variant> CallAsync(GodotObject target, string method, SceneTree tree,
        params Variant[] arguments)
    {
        var script = GD.Load<GDScript>("res://addons/addressables/dotnet/task_bridge.gd");
        using var bridge = script.New().AsGodotObject();
        bridge.Call("run", target, method, new Godot.Collections.Array(arguments));
        while (!bridge.Get("is_done").AsBool())
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        return bridge.Get("result");
    }

    /// <summary>Close, await pending resource/HTTP work, then queue-free the runtime Node.</summary>
    /// <returns>A task that completes after pending work drains and Node deletion is queued.</returns>
    /// <remarks>Does not dispose caller handles or instances. A second call returns immediately rather than joining the first task.</remarks>
    public async Task ShutdownAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await CallAsync(_runtime, "shutdown", _runtime.GetTree());
        _runtime.QueueFree();
    }

    /// <summary>Close and queue-free without waiting; prefer ShutdownAsync for asynchronous cleanup.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (!GodotObject.IsInstanceValid(_runtime)) return;
        _runtime.Call("close");
        // Immediate removal drains remaining engine requests and can briefly block; prefer ShutdownAsync.
        _runtime.QueueFree();
    }
}

/// <summary>One acquisition token; Dispose releases only this owner.</summary>
/// <typeparam name="T">Expected Resource result type.</typeparam>
/// <remarks>Do not dispose shared Resource results to release ownership. Explicit token disposal is deterministic.</remarks>
public sealed class AssetHandle<T> : IDisposable where T : Resource
{
    private GodotObject? _handle;
    private readonly SceneTree _tree;

    /// <summary>Wrap one GDScript acquisition token and the scene tree used to await its completion.</summary>
    internal AssetHandle(GodotObject handle, SceneTree tree)
        => (_handle, _tree, Key) = (handle, tree, handle.Get("key").AsString());

    /// <summary>Catalog identity recorded when this token was acquired.</summary>
    public string Key { get; }

    /// <summary>Whether loading ended or the token was disposed; not a success flag.</summary>
    public bool IsDone => _handle is null || _handle.Get("is_done").AsBool();

    /// <summary>loading, succeeded, failed or released, including C# result type mismatches.</summary>
    public string Status
    {
        get
        {
            var status = _handle?.Get("status").AsString() ?? "released";
            return status == "succeeded" && GetResult() is null ? "failed" : status;
        }
    }

    /// <summary>Operation/type error, or a dedicated message after release.</summary>
    public string Error => _handle is null ? "Handle has been released."
        : _handle.Get("status").AsString() == "succeeded" && GetResult() is null
            ? $"Expected {typeof(T).Name}, got {_handle.Call("get_result").AsGodotObject()?.GetClass()}."
            : _handle.Get("error").AsString();

    /// <summary>ResourceLoader progress, excluding download bytes; terminal tokens report 1.0.</summary>
    public float Progress => _handle?.Get("progress").AsSingle() ?? 1.0f;

    /// <summary>Borrow the typed result after success, or null while loading/failed/released.</summary>
    public T? GetResult() => _handle?.Call("get_result").AsGodotObject() as T;

    /// <summary>Wait for a terminal state and return this token, including failure/release; cancellation disposes it.</summary>
    public async Task<AssetHandle<T>> WaitAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            while (!IsDone)
            {
                await _tree.ToSignal(_tree, SceneTree.SignalName.ProcessFrame);
                cancellationToken.ThrowIfCancellationRequested();
            }
            return this;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Await frames and return T; failure or cancellation automatically disposes this token.</summary>
    /// <param name="cancellationToken">Cancels this token, not handles created by another Load call.</param>
    /// <returns>A borrowed Resource whose use is covered by this handle's ownership.</returns>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <exception cref="ObjectDisposedException">The token was disposed before or during the wait.</exception>
    /// <exception cref="InvalidOperationException">Loading or the result type check failed.</exception>
    /// <remarks>Independent consumers need separate Load calls; multiple GetAsync calls on one handle share ownership.</remarks>
    public async Task<T> GetAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            ObjectDisposedException.ThrowIf(_handle is null, this);
            await WaitAsync(cancellationToken);
            ObjectDisposedException.ThrowIf(Status == "released", this);
            return GetResult() ?? throw new InvalidOperationException(Error);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Idempotently release the GDScript token without deleting packs or disk cache.</summary>
    public void Dispose()
    {
        _handle?.Call("release");
        _handle = null;
    }
}

/// <summary>Owns acquisitions for one feature; Dispose releases its tokens, not instantiated nodes.</summary>
public sealed class AssetScope : IDisposable
{
    private GodotObject? _scope;
    private readonly SceneTree _tree;

    internal AssetScope(GodotObject scope, SceneTree tree) => (_scope, _tree) = (scope, tree);

    /// <summary>Acquire a separate token by reference/key, or null after scope closure or owner loss.</summary>
    public AssetHandle<T>? Acquire<T>(Variant reference, string? expectedType = null) where T : Resource
    {
        var handle = _scope?.Call("acquire", reference, AddressablesClient.NativeType<T>(expectedType)).AsGodotObject();
        return handle is null ? null : new AssetHandle<T>(handle, _tree);
    }

    /// <summary>Start a batch and await in order; on failure roll back only this batch, preserving earlier ownership.</summary>
    public async Task<bool> LoadAllAsync(Godot.Collections.Array references)
        => _scope is not null && (await AddressablesClient.CallAsync(_scope, "load_all", _tree, references)).AsBool();

    /// <summary>Find the first matching unreleased token, including loading/failed tokens, or null.</summary>
    /// <remarks>The wrapper shares that token; disposing it releases the scope's acquisition too.</remarks>
    public AssetHandle<T>? GetHandle<T>(Variant reference) where T : Resource
    {
        var handle = _scope?.Call("get_handle", reference).AsGodotObject();
        return handle is null ? null : new AssetHandle<T>(handle, _tree);
    }

    /// <summary>Idempotently close this scope and release every retained token.</summary>
    public void Dispose()
    {
        _scope?.Call("release");
        _scope = null;
    }
}

/// <summary>Authoring helpers for lightweight GDScript AddressableReference resources.</summary>
public static class AssetReference
{
    /// <summary>Create reference metadata using an existing UID or the path; does not load the target.</summary>
    public static Resource FromPath(string path)
        => (Resource)GD.Load<GDScript>("res://addons/addressables/runtime/asset_reference.gd")
            .Call("from_path", path).AsGodotObject();

    /// <summary>Resolve the current UID mapping, falling back to the reference's authoring source path.</summary>
    public static string ResolveSource(Resource reference) => reference.Call("resolve_source").AsString();
}
