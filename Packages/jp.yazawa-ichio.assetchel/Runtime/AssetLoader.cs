using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Assetchel.Logger;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Assetchel
{
	/// <summary>
	/// Assetchel の入口。読み込みには必ず持ち主（GameObject / Component / <see cref="AssetScope"/>）を渡す。
	/// 返す <c>ValueTask</c> は 1 回だけ待てる。
	/// </summary>
	public static class AssetLoader
	{
		static AssetchelRuntime s_Runtime;
		static readonly List<EntryInfo> s_PreloadEntries = new List<EntryInfo>();

		/// <summary>Resources から読むキーの表。<see cref="Shutdown"/> では消さない。</summary>
		static ResourceRegistry s_Resources;

		/// <summary>読み分け。Resources の読み込みにも使うので、核とは別に持ち、<see cref="Shutdown"/> では消さない。</summary>
		static readonly Dictionary<string, string> s_Variants = new Dictionary<string, string>(StringComparer.Ordinal);

		/// <summary>前回の終了で閉じ始めたバンドル。閉じ終わるまで、次の初期化で同じバンドルを開けない。</summary>
		static readonly List<(AssetBundleUnloadOperation Operation, Stream Stream)> s_Unloading =
			new List<(AssetBundleUnloadOperation, Stream)>();

		static Task s_ShuttingDown;
		static bool s_Initializing;
		static AssetchelSetup s_Setup;
		static Func<AssetchelError, ValueTask<bool>> s_ErrorHandler;
		static Action<AssetchelRetryRequest> s_RetryHandler;
		static AssetchelDevelopmentFaults s_DevelopmentFaults;

		public static bool IsInitialized => s_Runtime != null;

		/// <summary><see cref="InitializeResources"/> が済んでいるか。<see cref="InitializeAsync"/> の後も true。</summary>
		public static bool IsResourcesInitialized => s_Resources != null;

#if UNITY_EDITOR
		/// <summary>Editor では一覧のファイルを使わず、ライブラリの Editor 側が規則から求めたものを使う。</summary>
		internal static Func<ResourceRegistry> EditorResources;
#endif

		/// <summary>
		/// Resources から読むキーを読めるようにする。同期で、ファイルも通信も使わない。2 回目からは何もしない。
		/// <see cref="InitializeAsync"/> と <see cref="Initialize"/> も最初に呼ぶ。<see cref="Shutdown"/> の後も残る。
		/// </summary>
		public static void InitializeResources()
		{
			if (s_Resources != null)
			{
				return;
			}
			ResourceRegistry resources = null;
#if UNITY_EDITOR
			resources = EditorResources?.Invoke();
#endif
			s_Resources = resources ?? ResourceRegistry.LoadFromResources();
			Log.Info("Resources ready ({0} keys)", s_Resources.Count);
			WatchPlayMode();
		}

		/// <summary>ドメインを再読み込みしない設定でも、Play モードを抜けたら状態を捨てる。</summary>
		static void WatchPlayMode()
		{
#if UNITY_EDITOR
			UnityEditor.EditorApplication.playModeStateChanged -= OnPlayModeChanged;
			UnityEditor.EditorApplication.playModeStateChanged += OnPlayModeChanged;
#endif
		}

		/// <summary>Resources から読むキーか。読み分けは見ない。</summary>
		public static bool IsResourceKey(string key)
		{
			return RequireResources().Contains(key);
		}

		/// <summary>テストと Play モードの終了で、Resources の表と読み分けを捨てる。</summary>
		internal static void ResetResources()
		{
			s_Resources = null;
			s_Variants.Clear();
		}

		static ResourceRegistry RequireResources()
		{
			return s_Resources ?? throw new InvalidOperationException(
				"Assetchel Resources are not initialized. Call InitializeResources or InitializeAsync first.");
		}

		static bool TryGetResource(string key, out ResourceEntryData entry)
		{
			entry = null;
			return s_Resources != null && s_Resources.TryResolve(key, s_Variants, out entry);
		}

		/// <summary>Resources だけを用意した状態か。このときバンドルのキーは無いものとして扱う。</summary>
		static bool ResourcesOnly => s_Runtime == null && s_Resources != null;

		/// <summary>全てのエラーを流す。再試行する失敗も流す。</summary>
		public static event Action<AssetchelError> Error;

		/// <summary>
		/// エラーの扱いが問い合わせのとき、再試行を使い切ったら呼ぶ。true で取り直し、false か未登録なら失敗にする。
		/// </summary>
		public static Func<AssetchelError, ValueTask<bool>> ErrorHandler
		{
			get => s_ErrorHandler;
			set
			{
				s_ErrorHandler = value;
				if (s_Runtime != null)
				{
					s_Runtime.ErrorHandler = value;
				}
			}
		}

		/// <summary>
		/// 再試行できる取得の失敗で、暗黙の再試行を使い切ったときに呼ぶ。<see cref="AssetchelRetryRequest.Retry"/> か
		/// <see cref="AssetchelRetryRequest.Abort"/> で答える。未登録か回数を使い切ったら、エラーの扱いに従う。
		/// </summary>
		public static Action<AssetchelRetryRequest> RetryHandler
		{
			get => s_RetryHandler;
			set
			{
				s_RetryHandler = value;
				if (s_Runtime != null)
				{
					s_Runtime.RetryHandler = value;
				}
			}
		}

		/// <summary>故障の注入。開発ビルドと Editor でだけ効く。</summary>
		public static AssetchelDevelopmentFaults DevelopmentFaults
		{
			get => s_DevelopmentFaults;
			set
			{
				s_DevelopmentFaults = value;
				if (s_Runtime != null)
				{
					s_Runtime.DevelopmentFaults = value;
				}
			}
		}

		/// <summary>差し替えると次のフレームから効く。</summary>
		public static AssetchelTuning Tuning
		{
			get => Runtime.Tuning;
			set => Runtime.Tuning = value ?? throw new ArgumentNullException(nameof(value));
		}

		static AssetchelRuntime Runtime
			=> s_Runtime ?? throw new InvalidOperationException("Assetchel is not initialized. Call InitializeAsync first.");

		/// <summary>手元に目録が無ければ取得元から取る。前回の <see cref="ShutdownAsync"/> が閉じ終わるのを待ってから始める。</summary>
		public static async ValueTask InitializeAsync(AssetchelSetup setup, CancellationToken cancellation = default)
		{
			RequireNotInitialized(setup);
			InitializeResources();
			s_Initializing = true;
			try
			{
				// 同じバンドルは 2 つ開けないので、前回の終了で閉じている途中のものを待つ
				if (s_ShuttingDown != null)
				{
					try
					{
						await s_ShuttingDown;
					}
					catch (Exception exception)
					{
						// 失敗は ShutdownAsync を呼んだ側に返してある。ここで投げ直すと、以後ずっと初期化できない
						Log.Warning("the previous shutdown failed: {0}", exception.Message);
					}
				}
				while (FinishUnloads(false) > 0)
				{
					await Awaitable.NextFrameAsync(cancellation);
				}
				var app = CurrentApp();
				var plainFolder = PlainFolder;
				var (catalog, hash, cached, builtin) = await Task.Run(() =>
				{
					ClearPlainFolder(plainFolder);
					CatalogRegistry.ForgetIfAppChanged(setup.CacheRoot, app);
					CatalogRegistry.FinishSwitch(setup.CacheRoot);
					var (data, version) = ReadLocalCatalog(setup.Package, setup.CacheRoot, setup.BuiltinRoot);
					return (data, version, ListFiles(setup.CacheRoot), ListFiles(setup.BuiltinRoot));
				});
				if (IsUrl(setup.BuiltinRoot))
				{
					// UnityWebRequest はメインスレッドで使う
					builtin = await ListUrlFilesAsync(setup.BuiltinRoot, cancellation);
					if (catalog == null)
					{
						(catalog, hash) = await ReadUrlCatalogAsync(setup.BuiltinRoot, setup.Package, cancellation);
					}
				}
				var runtime = CreateRuntime(setup, cached, s_Resources);
				try
				{
					runtime.SetPackageRoot(setup.Package, setup.BuiltinRoot, null, builtin, null);
					if (catalog == null)
					{
						(catalog, hash) = await FetchCatalogAsync(runtime, setup, setup.Package, setup.RemoteBaseUrl,
							new CatalogFetch(runtime, default, cancellation));
					}
					runtime.AddPackage(await PrepareAsync(catalog, hash));
				}
				catch
				{
					runtime.Discard();
					throw;
				}
				Start(runtime);
			}
			finally
			{
				s_Initializing = false;
			}
		}

		/// <summary>手元に目録が要る。<see cref="ShutdownAsync"/> の途中なら投げる。</summary>
		public static void Initialize(AssetchelSetup setup)
		{
			RequireNotInitialized(setup);
			if (s_ShuttingDown != null && !s_ShuttingDown.IsCompleted)
			{
				throw new InvalidOperationException("ShutdownAsync is still in progress. Use InitializeAsync to wait for it.");
			}
			InitializeResources();
			FinishUnloads(true);
			ClearPlainFolder(PlainFolder);
			Start(CreateLocal(setup, s_Resources));
		}

		/// <summary>閉じ終わったものを片付け、残っている数を返す。</summary>
		static int FinishUnloads(bool wait)
		{
			for (var i = s_Unloading.Count - 1; i >= 0; i--)
			{
				var (operation, stream) = s_Unloading[i];
				if (wait)
				{
					operation.WaitForCompletion();
				}
				else if (!operation.isDone)
				{
					continue;
				}
				stream?.Dispose();
				s_Unloading.RemoveAt(i);
			}
			return s_Unloading.Count;
		}

		/// <summary>手元の目録だけで核を作る。<see cref="AssetLoader"/> には結ばない（Editor の道具が別に持つ）。</summary>
		/// <param name="reserved">目録が使えないキー（Resources から読むもの）。</param>
		internal static AssetchelRuntime CreateLocal(AssetchelSetup setup, ResourceRegistry reserved = null)
		{
			if (setup == null)
			{
				throw new ArgumentNullException(nameof(setup));
			}
			CatalogRegistry.ForgetIfAppChanged(setup.CacheRoot, CurrentApp());
			CatalogRegistry.FinishSwitch(setup.CacheRoot);
			var (catalog, hash) = ReadLocalCatalog(setup.Package, setup.CacheRoot, setup.BuiltinRoot);
			if (catalog == null && IsUrl(setup.BuiltinRoot))
			{
				(catalog, hash) = ReadUrlCatalog(setup.BuiltinRoot, setup.Package);
			}
			if (catalog == null)
			{
				throw new FileNotFoundException($"Catalog not found: {setup.Package} ({setup.CacheRoot} / {setup.BuiltinRoot})");
			}
			var runtime = CreateRuntime(setup, ListFiles(setup.CacheRoot), reserved);
			try
			{
				runtime.SetPackageRoot(setup.Package, setup.BuiltinRoot, null, ListFilesNow(setup.BuiltinRoot), null);
				runtime.AddPackage(catalog, hash);
			}
			catch
			{
				runtime.Discard();
				throw;
			}
			return runtime;
		}

		internal static void AddLocalPackage(AssetchelRuntime runtime, string name, AssetPackageSource source)
		{
			var (catalog, hash) = ReadLocalCatalog(name, runtime.Setup.CacheRoot, source?.LocalRoot);
			if (catalog == null && IsUrl(source?.LocalRoot))
			{
				(catalog, hash) = ReadUrlCatalog(source.LocalRoot, name);
			}
			if (catalog == null)
			{
				throw new FileNotFoundException($"Catalog not found: {name} ({runtime.Setup.CacheRoot} / {source?.LocalRoot})");
			}
			runtime.SetPackageRoot(name, source?.LocalRoot, source?.RemoteBaseUrl, ListFilesNow(source?.LocalRoot), source?.Crypto);
			try
			{
				runtime.AddPackage(catalog, hash);
			}
			catch
			{
				runtime.ForgetPackageRoot(name);
				throw;
			}
		}

		static void RequireNotInitialized(AssetchelSetup setup)
		{
			if (setup == null)
			{
				throw new ArgumentNullException(nameof(setup));
			}
			if (s_Runtime != null)
			{
				throw new InvalidOperationException("Assetchel is already initialized. Call Shutdown first.");
			}
			if (s_Initializing)
			{
				throw new InvalidOperationException("Assetchel is being initialized by another InitializeAsync call.");
			}
		}

		static AssetchelRuntime CreateRuntime(AssetchelSetup setup, HashSet<string> cached, ResourceRegistry reserved)
		{
			var runtime = new AssetchelRuntime(setup, cached)
			{
				OnError = error => Error?.Invoke(error),
				ErrorHandler = s_ErrorHandler,
				RetryHandler = s_RetryHandler,
				DevelopmentFaults = s_DevelopmentFaults,
			};
			runtime.Registry.Reserved = reserved;
			return runtime;
		}

		static void Start(AssetchelRuntime runtime)
		{
			foreach (var pair in s_Variants)
			{
				runtime.SetVariant(pair.Key, pair.Value);
			}
			s_Runtime = runtime;
			s_Setup = SetupOf(runtime);
			Log.Info("initialized {0} (cache {1}, built-in {2}, remote {3})", s_Setup.Package, s_Setup.CacheRoot, s_Setup.BuiltinRoot, s_Setup.RemoteBaseUrl);
			if (Application.isPlaying)
			{
				AssetchelScheduler.Install(runtime.Tick);
			}
			Application.quitting -= Shutdown;
			Application.quitting += Shutdown;
			WatchPlayMode();
		}

		static AssetchelSetup SetupOf(AssetchelRuntime runtime) => runtime.Setup;

		/// <summary>復号した平文の置き場。</summary>
		static string PlainFolder => Path.Combine(Application.temporaryCachePath, "Assetchel");

		static void ClearPlainFolder(string folder)
		{
			if (!Directory.Exists(folder))
			{
				return;
			}
			foreach (var file in Directory.GetFiles(folder))
			{
				try
				{
					File.Delete(file);
				}
				catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
				{
					Log.Warning("cannot delete the decrypted file: {0}", exception.Message);
				}
			}
		}

		/// <summary>
		/// 今のアプリの版をテストから差し替える。手元の目録を作ったときと版が違えば、手元の目録を捨てる。返す値が null なら比べない。
		/// </summary>
		internal static Func<string> AppVersionOverride;

		static string CurrentApp()
		{
			if (AppVersionOverride != null)
			{
				return AppVersionOverride();
			}
			return Application.isEditor ? null : Application.version + "\n" + Application.buildGUID;
		}

		/// <summary>同梱の置き場が URL なら読まない。URL はメインスレッドで別に読む。</summary>
		static (CatalogData Data, string Hash) ReadLocalCatalog(string package, string cacheRoot, string localRoot)
		{
			(CatalogData Data, string Hash) found;
			try
			{
				found = CatalogRegistry.ReadLocal(cacheRoot, package);
			}
			catch (Exception exception) when (exception is FormatException || exception is ArgumentException || exception is IOException)
			{
				// 取得した置き場の目録が壊れていると、残したままでは毎回起動に失敗する。版の記録を消して、無いものとして取り直す
				Log.Warning("the cached catalog of {0} is broken and will be fetched again: {1}", package, exception.Message);
				CatalogRegistry.ForgetCached(cacheRoot, package);
				found = (null, null);
			}
			if (found.Data == null && !IsUrl(localRoot))
			{
				found = CatalogRegistry.ReadLocal(localRoot, package);
			}
			return found;
		}

		/// <summary>置き場が URL か。Android の StreamingAssets は APK の中にあり、ファイルとしては読めない。</summary>
		static bool IsUrl(string root) => BuiltinUrl.IsUrl(root);

		/// <summary>メインスレッドの外で作る。表に足すのはメインスレッドで行う。</summary>
		static Task<PreparedPackage> PrepareAsync(CatalogData catalog, string hash)
		{
			return Task.Run(() => CatalogRegistry.Prepare(catalog, hash));
		}

		/// <summary>URL の置き場から目録を読む。無ければ null。</summary>
		static async ValueTask<(CatalogData Data, string Hash)> ReadUrlCatalogAsync(string root, string package, CancellationToken cancellation)
		{
			var version = await ReadUrlTextAsync(root + "/" + package + ".version", cancellation);
			if (version == null)
			{
				return (null, null);
			}
			var hash = version.Trim();
			var json = await ReadUrlTextAsync(root + "/" + CatalogRegistry.CatalogFileName(package, hash), cancellation);
			return json == null ? (null, null) : (await Task.Run(() => CatalogData.Parse(json)), hash);
		}

		static (CatalogData Data, string Hash) ReadUrlCatalog(string root, string package)
		{
			var version = ReadUrlText(root + "/" + package + ".version");
			if (version == null)
			{
				return (null, null);
			}
			var hash = version.Trim();
			var json = ReadUrlText(root + "/" + CatalogRegistry.CatalogFileName(package, hash));
			return json == null ? (null, null) : (CatalogData.Parse(json), hash);
		}

		static async ValueTask<HashSet<string>> ListUrlFilesAsync(string root, CancellationToken cancellation)
		{
			return ParseFilesList(await ReadUrlTextAsync(root + "/" + CatalogRegistry.FilesListName, cancellation));
		}

		static HashSet<string> ListFilesNow(string root)
		{
			return IsUrl(root) ? ParseFilesList(ReadUrlText(root + "/" + CatalogRegistry.FilesListName)) : ListFiles(root);
		}

		static HashSet<string> ParseFilesList(string text)
		{
			var files = new HashSet<string>(StringComparer.Ordinal);
			if (text == null)
			{
				return files;
			}
			foreach (var line in text.Split('\n'))
			{
				var name = line.Trim();
				if (name.Length > 0)
				{
					files.Add(name);
				}
			}
			return files;
		}

		static ValueTask<string> ReadUrlTextAsync(string url, CancellationToken cancellation) => BuiltinUrl.ReadTextAsync(url, cancellation);

		static string ReadUrlText(string url) => BuiltinUrl.ReadText(url);

		static async ValueTask<byte[]> ReadBuiltinBytes(AssetchelRuntime runtime, RawState raw, string url, CancellationToken cancellation)
		{
			try
			{
				return await BuiltinUrl.ReadBytesAsync(url, cancellation);
			}
			catch (IOException error)
			{
				runtime.RaiseError(AssetchelErrorKind.Storage, raw.Label, error, url);
				throw;
			}
		}

		static HashSet<string> ListFiles(string root)
		{
			var files = new HashSet<string>(StringComparer.Ordinal);
			if (string.IsNullOrEmpty(root) || IsUrl(root) || !Directory.Exists(root))
			{
				return files;
			}
			foreach (var path in Directory.EnumerateFiles(root))
			{
				files.Add(Path.GetFileName(path));
			}
			return files;
		}

		/// <summary>その場で全部閉じる。解放されていない読み込みが残っていても失敗にせず、警告に一覧を出す。</summary>
		public static void Shutdown()
		{
			var runtime = s_Runtime;
			if (runtime == null)
			{
				return;
			}
			s_Runtime = null;
			s_Setup = null;
			AssetchelScheduler.Uninstall();
			var result = runtime.Shutdown();
			ClearPlainFolder(PlainFolder);
			WarnLeftovers(result);
		}

		/// <summary>閉じ始めるまでを待つ。閉じ終わるのは次の <see cref="InitializeAsync"/> が待つ。</summary>
		public static ValueTask ShutdownAsync()
		{
			var runtime = s_Runtime;
			if (runtime == null)
			{
				return default;
			}
			s_Runtime = null;
			s_Setup = null;
			AssetchelScheduler.Uninstall();
			// 止める途中で走った続きが初期化しても、この終了を待つよう先に記録する
			var completion = new TaskCompletionSource<bool>();
			s_ShuttingDown = completion.Task;
			_ = CompleteShutdown(runtime, completion);
			return new ValueTask(completion.Task);
		}

		static async Task CompleteShutdown(AssetchelRuntime runtime, TaskCompletionSource<bool> completion)
		{
			try
			{
				await ShutdownCore(runtime);
				completion.TrySetResult(true);
			}
			catch (Exception exception)
			{
				completion.TrySetException(exception);
			}
		}

		static async ValueTask ShutdownCore(AssetchelRuntime runtime)
		{
			var result = await runtime.ShutdownAsync();
			s_Unloading.AddRange(result.Unloading);
			ClearPlainFolder(PlainFolder);
			WarnLeftovers(result);
		}

		static void WarnLeftovers(ShutdownResult result)
		{
			if (result.Leftovers != null)
			{
				Log.Warning("unreleased loads remained\n{0}", result.Leftovers);
			}
		}

		/// <summary>前回の終了で閉じ始めたバンドルの数。</summary>
		public static int UnloadingCount => s_Unloading.Count;

#if UNITY_EDITOR
		static void OnPlayModeChanged(UnityEditor.PlayModeStateChange change)
		{
			if (change == UnityEditor.PlayModeStateChange.ExitingPlayMode)
			{
				Shutdown();
				FinishUnloads(true);
				s_ShuttingDown = null;
				ResetResources();
			}
		}
#endif

		public static ValueTask<T> LoadAsync<T>(string key, Component owner, AssetLoadOptions options = default) where T : Object
			=> Load<T>(key, owner, options);

		public static ValueTask<T> LoadAsync<T>(string key, GameObject owner, AssetLoadOptions options = default) where T : Object
			=> Load<T>(key, owner, options);

		public static ValueTask<T> LoadAsync<T>(string key, AssetScope owner, AssetLoadOptions options = default) where T : Object
			=> Load<T>(key, owner, options);

		public static ValueTask<T> LoadAsync<T>(AssetRef<T> reference, Component owner, AssetLoadOptions options = default) where T : Object
			=> Load<T>(reference.Key, owner, options);

		public static ValueTask<T> LoadAsync<T>(AssetRef<T> reference, GameObject owner, AssetLoadOptions options = default) where T : Object
			=> Load<T>(reference.Key, owner, options);

		public static ValueTask<T> LoadAsync<T>(AssetRef<T> reference, AssetScope owner, AssetLoadOptions options = default) where T : Object
			=> Load<T>(reference.Key, owner, options);

		/// <summary>手元に無ければ通信せずに <c>IsLoaded = false</c> を返す。</summary>
		public static ValueTask<AssetLoadResult<T>> TryCacheLoadAsync<T>(string key, Component owner, AssetLoadOptions options = default) where T : Object
			=> TryCacheLoad<T>(key, owner, options);

		public static ValueTask<AssetLoadResult<T>> TryCacheLoadAsync<T>(string key, GameObject owner, AssetLoadOptions options = default) where T : Object
			=> TryCacheLoad<T>(key, owner, options);

		public static ValueTask<AssetLoadResult<T>> TryCacheLoadAsync<T>(string key, AssetScope owner, AssetLoadOptions options = default) where T : Object
			=> TryCacheLoad<T>(key, owner, options);

		public static ValueTask<AssetLoadResult<T>> TryCacheLoadAsync<T>(AssetRef<T> reference, Component owner, AssetLoadOptions options = default) where T : Object
			=> TryCacheLoad<T>(reference.Key, owner, options);

		public static ValueTask<AssetLoadResult<T>> TryCacheLoadAsync<T>(AssetRef<T> reference, GameObject owner, AssetLoadOptions options = default) where T : Object
			=> TryCacheLoad<T>(reference.Key, owner, options);

		public static ValueTask<AssetLoadResult<T>> TryCacheLoadAsync<T>(AssetRef<T> reference, AssetScope owner, AssetLoadOptions options = default) where T : Object
			=> TryCacheLoad<T>(reference.Key, owner, options);

		/// <summary>読んだ後の <c>LoadAsync</c> はその場で返る。</summary>
		public static ValueTask PreloadAsync(IReadOnlyList<string> keys, Component owner, AssetLoadOptions options = default)
			=> Preload(keys, owner, options);

		public static ValueTask PreloadAsync(IReadOnlyList<string> keys, GameObject owner, AssetLoadOptions options = default)
			=> Preload(keys, owner, options);

		public static ValueTask PreloadAsync(IReadOnlyList<string> keys, AssetScope owner, AssetLoadOptions options = default)
			=> Preload(keys, owner, options);

		/// <summary>読んだものを持つ <see cref="AssetScope"/> を返す。失敗したら作った <see cref="AssetScope"/> は破棄する。</summary>
		public static async ValueTask<AssetScope> PreloadScopeAsync(IReadOnlyList<string> keys, AssetLoadOptions options = default)
		{
			var scope = new AssetScope(nameof(PreloadScopeAsync));
			try
			{
				await PreloadAsync(keys, scope, options);
				return scope;
			}
			catch
			{
				scope.Dispose();
				throw;
			}
		}

		/// <summary>生成したインスタンス自身が、元のプレハブの持ち主になる。</summary>
		public static ValueTask<GameObject> InstantiateAsync(string key, Transform parent, AssetLoadOptions options = default)
			=> Instantiate(key, parent, options);

		public static ValueTask<GameObject> InstantiateAsync(AssetRef<GameObject> reference, Transform parent, AssetLoadOptions options = default)
			=> Instantiate(reference.Key, parent, options);

		/// <summary>
		/// Resources から読むキーを、その場で読む。バンドルのキーなら <see cref="InvalidOperationException"/>。
		/// 参照の数は数えない。持ち主は、ほかの読み込みとそろえるために受け取る。
		/// </summary>
		public static T LoadResource<T>(string key, Component owner) where T : Object
			=> LoadResourceSync<T>(key, owner);

		public static T LoadResource<T>(string key, GameObject owner) where T : Object
			=> LoadResourceSync<T>(key, owner);

		public static T LoadResource<T>(string key, AssetScope owner) where T : Object
			=> LoadResourceSync<T>(key, owner);

		public static T LoadResource<T>(AssetRef<T> reference, Component owner) where T : Object
			=> LoadResourceSync<T>(reference.Key, owner);

		public static T LoadResource<T>(AssetRef<T> reference, GameObject owner) where T : Object
			=> LoadResourceSync<T>(reference.Key, owner);

		public static T LoadResource<T>(AssetRef<T> reference, AssetScope owner) where T : Object
			=> LoadResourceSync<T>(reference.Key, owner);

		/// <summary>シーンが閉じたらバンドルを手放す。Play モード中にだけ使える。</summary>
		public static ValueTask<Scene> LoadSceneAsync(string key, LoadSceneMode mode, AssetLoadOptions options = default)
			=> LoadScene(key, mode, options);

		public static ValueTask<Scene> LoadSceneAsync(SceneRef reference, LoadSceneMode mode, AssetLoadOptions options = default)
			=> LoadScene(reference.Key, mode, options);

		/// <summary>持ち主が破棄されたら取り消す。</summary>
		public static ValueTask<byte[]> LoadRawAsync(string key, Component owner, AssetLoadOptions options = default)
			=> LoadRaw(key, owner, options);

		public static ValueTask<byte[]> LoadRawAsync(string key, GameObject owner, AssetLoadOptions options = default)
			=> LoadRaw(key, owner, options);

		public static ValueTask<byte[]> LoadRawAsync(string key, AssetScope owner, AssetLoadOptions options = default)
			=> LoadRaw(key, owner, options);

		/// <summary>暗号化していれば一時ファイルに復号し、持ち主が全部手放したら消す。WebGL では URL を返す。</summary>
		public static ValueTask<string> GetRawPathAsync(string key, Component owner, AssetLoadOptions options = default)
			=> GetRawPath(key, owner, options);

		public static ValueTask<string> GetRawPathAsync(string key, GameObject owner, AssetLoadOptions options = default)
			=> GetRawPath(key, owner, options);

		public static ValueTask<string> GetRawPathAsync(string key, AssetScope owner, AssetLoadOptions options = default)
			=> GetRawPath(key, owner, options);

		/// <summary>
		/// 読み分け（例: <c>locale</c> を <c>ja</c>）を切り替える。読み込み済みのものは差し替えない。null で外す。
		/// 初期化の前でも設定でき、<see cref="Shutdown"/> しても残る。
		/// </summary>
		public static void SetVariant(string name, string value)
		{
			if (name == null)
			{
				throw new ArgumentNullException(nameof(name));
			}
			if (value == null)
			{
				s_Variants.Remove(name);
			}
			else
			{
				s_Variants[name] = value;
			}
			s_Runtime?.SetVariant(name, value);
			WatchPlayMode();
		}

#if UNITY_EDITOR
		/// <summary>
		/// 初期化のときの値を使う。既定ではライブラリの Editor 側が差し込む。null なら Play モードでも AssetDatabase から読む。
		/// </summary>
		public static IAssetchelEditorHook EditorHook { get; set; }
#endif

		/// <summary>そのキーに要るバンドルが全部手元にあるか。</summary>
		public static bool IsDownloaded(string key)
		{
			if (TryGetResource(key, out _))
			{
				return true;
			}
			if (ResourcesOnly)
			{
				throw new AssetKeyNotFoundException(key);
			}
			var runtime = Runtime;
			if (!runtime.TryGetEntry(key, out var entry))
			{
				throw new AssetKeyNotFoundException(key);
			}
			return runtime.IsLocal(entry);
		}

		/// <summary>閉じ待ちのバンドルを、猶予を待たずにその場で閉じる。</summary>
		public static void UnloadUnused()
		{
			Runtime.UnloadUnused();
		}

		public static void ReleaseAll()
		{
			Runtime.ReleaseAll();
		}

		/// <summary>
		/// 目録は、取得した置き場、<paramref name="source"/> の置き場、取得元の順に探す。
		/// 依存するパッケージが未連結か、使うバンドルのハッシュが合わなければ失敗する。
		/// </summary>
		/// <param name="options">取り消し・エラーの扱い・再試行だけを使う。</param>
		public static async ValueTask AddPackageAsync(string name, AssetPackageSource source = null, AssetLoadOptions options = default)
		{
			var runtime = Runtime;
			var setup = s_Setup;
			if (runtime.Registry.TryGetPackage(name, out _))
			{
				throw new InvalidOperationException("Package is already added: " + name);
			}
			var localRoot = source?.LocalRoot;
			var (catalog, hash, files) = await Task.Run(() =>
			{
				var (data, version) = ReadLocalCatalog(name, setup.CacheRoot, localRoot);
				return (data, version, ListFiles(localRoot));
			});
			if (IsUrl(localRoot))
			{
				files = await ListUrlFilesAsync(localRoot, options.Cancellation);
				if (catalog == null)
				{
					(catalog, hash) = await ReadUrlCatalogAsync(localRoot, name, options.Cancellation);
				}
			}
			var remote = source?.RemoteBaseUrl ?? setup.RemoteBaseUrl;
			var fetch = new CatalogFetch(runtime, options, options.Cancellation);
			var fromLocal = catalog != null;
			if (!fromLocal)
			{
				(catalog, hash) = await FetchCatalogAsync(runtime, setup, name, remote, fetch);
			}
			try
			{
				await Commit(catalog, hash);
			}
			catch (DependencyMismatchException mismatch) when (fromLocal && remote != null)
			{
				// 依存先だけを更新した後は、手元に残った前の版の目録が合わない。取得元の今の目録で足し直す
				Log.Info("local catalog of {0} does not match its dependencies, fetch it again: {1}", name, mismatch.Message);
				(catalog, hash) = await FetchCatalogAsync(runtime, setup, name, remote, fetch);
				await Commit(catalog, hash);
			}

			async Task Commit(CatalogData data, string version)
			{
				if (data.Package != name)
				{
					throw new InvalidOperationException($"Catalog package name mismatch: {name} / {data.Package}");
				}
				var prepared = await PrepareAsync(data, version);
				RequireSameRuntime(runtime);
				// 待つ間に同じ名前が足されていれば、置き場を上書きする前に止める。上書きすると、足された側の置き場を失う
				if (runtime.Registry.TryGetPackage(name, out _))
				{
					throw new InvalidOperationException("Package is already added: " + name);
				}
				runtime.SetPackageRoot(name, localRoot, source?.RemoteBaseUrl, files, source?.Crypto);
				try
				{
					runtime.AddPackage(prepared);
				}
				catch
				{
					runtime.ForgetPackageRoot(name);
					throw;
				}
			}
		}

		/// <summary>依存されているか、そのパッケージから読んだものが残っていれば失敗する。</summary>
		public static void RemovePackage(string name)
		{
			Runtime.RemovePackage(name);
		}

		/// <summary>版が違えば目録を取って手元に置く。適用は <see cref="ApplyUpdate"/> で行う。</summary>
		public static async ValueTask<AssetchelUpdateInfo> CheckUpdateAsync(string package = "base", CancellationToken cancellation = default)
		{
			var runtime = Runtime;
			var setup = s_Setup;
			if (!runtime.Registry.TryGetPackage(package, out var current))
			{
				throw new InvalidOperationException("Package is not added: " + package);
			}
			var remote = runtime.RemoteBaseUrlFor(package)
				?? throw new InvalidOperationException("No remote URL is set for the package: " + package);
			var fetch = new CatalogFetch(runtime, default, cancellation);
			var remoteHash = (await FetchTextAsync(runtime, setup, remote, package, package + ".version", AssetchelRequestKind.Version, fetch)).Trim();
			var info = new AssetchelUpdateInfo { Package = package, CurrentHash = current.CatalogHash, RemoteHash = remoteHash };
			if (string.Equals(remoteHash, current.CatalogHash, StringComparison.Ordinal))
			{
				return info;
			}
			var json = await FetchTextAsync(runtime, setup, remote, package, CatalogRegistry.CatalogFileName(package, remoteHash), AssetchelRequestKind.Catalog, fetch);
			var update = await Task.Run(() => CatalogRegistry.Prepare(CatalogData.Parse(json), remoteHash));
			if (update.Package.Name != package)
			{
				throw new InvalidOperationException($"Catalog package name mismatch: {package} / {update.Package.Name}");
			}
			if (!string.IsNullOrEmpty(setup.CacheRoot))
			{
				try
				{
					await Task.Run(() =>
					{
						Directory.CreateDirectory(setup.CacheRoot);
						CatalogRegistry.WriteReplacing(Path.Combine(setup.CacheRoot, CatalogRegistry.CatalogFileName(package, remoteHash)), json);
					});
				}
				catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
				{
					// 書けないまま適用すると、次の起動で版が指す目録が無いので、適用させない
					runtime.RaiseError(AssetchelErrorKind.Storage, package, error);
					throw;
				}
			}
			RequireSameRuntime(runtime);
			runtime.StageUpdate(update);
			info.HasUpdate = true;
			info.DownloadBytes = runtime.UpdateDownloadBytes(update);
			return info;
		}

		/// <summary>中身が変わるバンドルが使われているか、適用しないパッケージがそれに依存していれば失敗する。</summary>
		public static void ApplyUpdate(params string[] packages)
		{
			Runtime.ApplyUpdates(packages.Length == 0 ? new[] { "base" } : packages);
		}

		/// <summary>パッケージの手元に無いファイルを全部取る。失敗の後に続きから取るなら <see cref="CreatePredownload"/> を使う。</summary>
		public static ValueTask DownloadAsync(string package, AssetLoadOptions options = default, IProgress<AssetDownloadProgress> progress = null)
		{
			return CreatePredownload(new[] { package }).RunAsync(options, progress);
		}

		/// <summary>
		/// パッケージの全ファイルと、キーに要るもの（依存を含む）のうち、手元に無いものを対象にする。
		/// 取るのは <see cref="PredownloadContext.RunAsync"/> で、失敗しても同じ context で呼び直すと続きから取る。
		/// </summary>
		public static PredownloadContext CreatePredownload(IReadOnlyList<string> packages, IReadOnlyList<string> keys = null)
		{
			return Runtime.CreatePredownload(packages, keys);
		}

		/// <summary>これから取る合計のバイト数。0 なら取得は要らない。</summary>
		public static long GetDownloadSize(string package)
		{
			return Runtime.GetDownloadSize(package);
		}

		/// <summary>手元の置き場から、連結しているパッケージの目録に無いファイルを消す。開いているものと取得中のものは残す。</summary>
		public static int CleanCache()
		{
			return Runtime.CleanCache();
		}

		/// <summary>待つ間に終了か初期化のやり直しがあったら、終わった核に足して成功を返さないよう取り消しにする。</summary>
		static void RequireSameRuntime(AssetchelRuntime runtime)
		{
			if (!ReferenceEquals(s_Runtime, runtime))
			{
				throw new OperationCanceledException("Assetchel was shut down or reinitialized while waiting");
			}
		}

		internal static void ReleaseOwner(object owner)
		{
			s_Runtime?.ReleaseOwner(owner);
		}

		internal static void TransferOwner(object from, object to)
		{
			s_Runtime?.Owners.Transfer(from, to);
		}

		internal static void RequireOwner(object owner)
		{
			if (owner is null)
			{
				throw new ArgumentNullException(nameof(owner), "An owner is required");
			}
			if (owner is Object unityOwner && unityOwner == null)
			{
				throw new ArgumentException("The owner is destroyed", nameof(owner));
			}
			if (owner is AssetScope { IsDisposed: true } scope)
			{
				throw new ObjectDisposedException(scope.Name);
			}
		}

		internal static bool IsOwnerAlive(object owner)
		{
			return owner switch
			{
				Object unityOwner => unityOwner != null,
				AssetScope scope => !scope.IsDisposed,
				_ => true,
			};
		}

		static ValueTask<T> Load<T>(string key, object owner, AssetLoadOptions options) where T : Object
		{
			RequireOwner(owner);
			if (TryGetResource(key, out var resource))
			{
				return LoadResource<T>(key, resource, owner, options.Cancellation);
			}
			if (ResourcesOnly)
			{
				return new ValueTask<T>(Task.FromException<T>(ResourcesOnlyKeyNotFound(key)));
			}
			var runtime = Runtime;
			if (!runtime.TryGetEntry(key, out var entry))
			{
				return new ValueTask<T>(Task.FromException<T>(KeyNotFound(runtime, key)));
			}
			if (runtime.ReadsFromProject(entry, out var path))
			{
				return LoadFromAssetDatabase<T>(runtime, key, path);
			}
			if (runtime.ReadsBuiltSynchronously)
			{
				return LoadBuiltSynchronously<T>(runtime, entry);
			}
			var refused = runtime.CheckDownload(entry, options);
			if (refused != null)
			{
				return new ValueTask<T>(Task.FromException<T>(refused));
			}
			var lease = runtime.Acquire(entry, owner, options);
			if (runtime.TryGetLoaded(entry, typeof(T), out var loaded) && loaded is T value)
			{
				Log.Trace("loaded already {0} ({1})", key, typeof(T));
				return new ValueTask<T>(value);
			}
			var request = AssetRequest<T>.Rent();
			runtime.Begin(request, entry, typeof(T), lease, options);
			return request.Task;
		}

		static Exception KeyNotFound(AssetchelRuntime runtime, string key)
		{
			var error = new AssetKeyNotFoundException(key);
			runtime.RaiseError(AssetchelErrorKind.LoadAsset, key, error);
			return error;
		}

		static Exception ResourcesOnlyKeyNotFound(string key)
		{
			var error = new AssetKeyNotFoundException(key);
			ReportWithoutRuntime(AssetchelErrorKind.LoadAsset, key, error);
			return error;
		}

		/// <summary>Resources の読み込みは核が無くても動くので、核を通さずに <see cref="Error"/> へ流す。</summary>
		static void ReportWithoutRuntime(AssetchelErrorKind kind, string subject, Exception exception)
		{
			if (s_Runtime != null)
			{
				s_Runtime.RaiseError(kind, subject, exception);
				return;
			}
			Log.Error("{0} error: {1}: {2}", kind, subject, exception.Message);
			try
			{
				Error?.Invoke(new AssetchelError { Kind = kind, Subject = subject, Exception = exception, Attempt = 1 });
			}
			catch (Exception handlerException)
			{
				Log.Error("{0}", handlerException);
			}
		}

		/// <summary>
		/// Resources から読む。参照の数は数えず、持ち主は読み込みの途中で破棄されたかを見るだけに使う。
		/// Unity の読み込みは止められないので、取り消しは読み終えてから反映する。
		/// </summary>
		static ValueTask<T> LoadResource<T>(string key, ResourceEntryData entry, object owner, CancellationToken cancellation) where T : Object
		{
			if (!Application.isPlaying)
			{
				// Play モードの外ではフレームが進まないので、その場で読む
				try
				{
					return new ValueTask<T>(LoadResourceNow<T>(key, entry));
				}
				catch (Exception error)
				{
					return new ValueTask<T>(Task.FromException<T>(error));
				}
			}
			return LoadResourceLater<T>(key, entry, owner, cancellation);
		}

		static async ValueTask<T> LoadResourceLater<T>(string key, ResourceEntryData entry, object owner, CancellationToken cancellation) where T : Object
		{
			Log.Debug("load resource {0} ({1}): {2}", key, typeof(T), entry.Path);
			var request = Resources.LoadAsync(entry.Path, typeof(T));
			while (!request.isDone)
			{
				await Awaitable.NextFrameAsync();
			}
			cancellation.ThrowIfCancellationRequested();
			if (!IsOwnerAlive(owner))
			{
				throw new OperationCanceledException("The owner was destroyed: " + key);
			}
			return request.asset as T ?? throw ResourceMissing(key, entry, typeof(T));
		}

		static T LoadResourceNow<T>(string key, ResourceEntryData entry) where T : Object
		{
			return Resources.Load(entry.Path, typeof(T)) as T ?? throw ResourceMissing(key, entry, typeof(T));
		}

		static Exception ResourceMissing(string key, ResourceEntryData entry, Type type)
		{
			var error = new AssetchelResourceMissingException(key, entry.Path, type);
			ReportWithoutRuntime(AssetchelErrorKind.LoadAsset, key, error);
			return error;
		}

		static T LoadResourceSync<T>(string key, object owner) where T : Object
		{
			RequireOwner(owner);
			var resources = RequireResources();
			if (resources.TryResolve(key, s_Variants, out var entry))
			{
				return LoadResourceNow<T>(key, entry);
			}
			if (s_Runtime != null && key != null && s_Runtime.TryGetEntry(key, out _))
			{
				throw new InvalidOperationException("Not a Resources key: " + key + ". Use LoadAsync to load it from the bundles.");
			}
			throw ResourcesOnlyKeyNotFound(key);
		}

		static async ValueTask<AssetLoadResult<T>> AsLoadResult<T>(ValueTask<T> loading) where T : Object
		{
			return new AssetLoadResult<T>(true, await loading);
		}

		static ValueTask<AssetLoadResult<T>> TryCacheLoad<T>(string key, object owner, AssetLoadOptions options) where T : Object
		{
			RequireOwner(owner);
			if (TryGetResource(key, out var resource))
			{
				return AsLoadResult(LoadResource<T>(key, resource, owner, options.Cancellation));
			}
			if (ResourcesOnly)
			{
				return new ValueTask<AssetLoadResult<T>>(Task.FromException<AssetLoadResult<T>>(ResourcesOnlyKeyNotFound(key)));
			}
			var runtime = Runtime;
			if (!runtime.TryGetEntry(key, out var entry))
			{
				return new ValueTask<AssetLoadResult<T>>(Task.FromException<AssetLoadResult<T>>(KeyNotFound(runtime, key)));
			}
			if (runtime.ReadsFromProject(entry, out var path))
			{
				return Loaded(LoadFromAssetDatabase<T>(runtime, key, path));
			}
			if (!runtime.IsLocal(entry) && !runtime.TryGetLoaded(entry, typeof(T), out _))
			{
				Log.Debug("not local, skip {0}", key);
				return new ValueTask<AssetLoadResult<T>>(default(AssetLoadResult<T>));
			}
			if (runtime.ReadsBuiltSynchronously)
			{
				return Loaded(LoadBuiltSynchronously<T>(runtime, entry));
			}
			var lease = runtime.Acquire(entry, owner, options);
			if (runtime.TryGetLoaded(entry, typeof(T), out var asset) && asset is T value)
			{
				Log.Trace("loaded already {0} ({1})", key, typeof(T));
				return new ValueTask<AssetLoadResult<T>>(new AssetLoadResult<T>(true, value));
			}
			var request = TryRequest<T>.Rent();
			runtime.Begin(request, entry, typeof(T), lease, options);
			return request.Task;
		}

		static ValueTask Preload(IReadOnlyList<string> keys, object owner, AssetLoadOptions options)
		{
			RequireOwner(owner);
			if (keys == null)
			{
				throw new ArgumentNullException(nameof(keys));
			}
			if (s_Resources != null && s_Resources.Count > 0)
			{
				foreach (var key in keys)
				{
					if (TryGetResource(key, out _))
					{
						return PreloadWithResources(keys, owner, options);
					}
				}
			}
			return PreloadBundles(keys, owner, options);
		}

		/// <summary>Resources のものは数えないので、先に読み終えておけば、後でバンドルが失敗しても戻すものは無い。</summary>
		static async ValueTask PreloadWithResources(IReadOnlyList<string> keys, object owner, AssetLoadOptions options)
		{
			var loads = new List<Task>();
			var bundleKeys = new List<string>();
			foreach (var key in keys)
			{
				if (TryGetResource(key, out var resource))
				{
					loads.Add(LoadResource<Object>(key, resource, owner, options.Cancellation).AsTask());
				}
				else
				{
					bundleKeys.Add(key);
				}
			}
			await Task.WhenAll(loads);
			if (bundleKeys.Count > 0)
			{
				await PreloadBundles(bundleKeys, owner, options);
			}
		}

		static ValueTask PreloadBundles(IReadOnlyList<string> keys, object owner, AssetLoadOptions options)
		{
			if (ResourcesOnly && keys.Count > 0)
			{
				return new ValueTask(Task.FromException(ResourcesOnlyKeyNotFound(keys[0])));
			}
			var runtime = Runtime;
			// 呼び出しの中で利用側に戻らないので、一覧は使い回す
			var entries = s_PreloadEntries;
			entries.Clear();
			foreach (var key in keys)
			{
				if (!runtime.TryGetEntry(key, out var entry))
				{
					return new ValueTask(Task.FromException(KeyNotFound(runtime, key)));
				}
				if (!runtime.ReadsFromProject(entry, out _) && !runtime.ReadsBuiltSynchronously)
				{
					var refused = runtime.CheckDownload(entry, options);
					if (refused != null)
					{
						return new ValueTask(Task.FromException(refused));
					}
				}
				entries.Add(entry);
			}

			for (var i = entries.Count - 1; i >= 0; i--)
			{
				var entry = entries[i];
				ValueTask<Object> loaded;
				if (runtime.ReadsFromProject(entry, out var path))
				{
					loaded = LoadFromAssetDatabase<Object>(runtime, entry.Key, path);
				}
				else if (runtime.ReadsBuiltSynchronously)
				{
					loaded = LoadBuiltSynchronously<Object>(runtime, entry);
				}
				else
				{
					continue;
				}
				if (!loaded.IsCompletedSuccessfully)
				{
					return new ValueTask(loaded.AsTask());
				}
				entries.RemoveAt(i);
			}
			if (entries.Count == 0)
			{
				return default;
			}

			var preload = PreloadRequest.Rent();
			preload.Runtime = runtime;
			var pending = 0;
			foreach (var entry in entries)
			{
				var lease = runtime.Acquire(entry, owner, options);
				preload.Leases.Add((lease, lease.Generation));
				if (!runtime.TryGetLoaded(entry, typeof(Object), out _))
				{
					pending++;
				}
			}
			if (pending == 0)
			{
				preload.Recycle();
				return default;
			}
			preload.Expect(pending);
			for (var i = 0; i < entries.Count; i++)
			{
				if (runtime.TryGetLoaded(entries[i], typeof(Object), out _))
				{
					continue;
				}
				runtime.Begin(PreloadPart.Rent(preload), entries[i], typeof(Object), preload.Leases[i].Lease, options);
			}
			entries.Clear();
			return preload.Task;
		}

		static async ValueTask<GameObject> Instantiate(string key, Transform parent, AssetLoadOptions options)
		{
			var scope = new AssetScope("InstantiateAsync", key);
			try
			{
				var prefab = await LoadAsync<GameObject>(key, scope, options);
				GameObject instance;
				if (!Application.isPlaying || options.Instantiation == AssetInstantiation.Instantiate)
				{
					options.Cancellation.ThrowIfCancellationRequested();
					instance = Object.Instantiate(prefab, parent);
				}
				else
				{
					var operation = Object.InstantiateAsync(prefab, parent);
					try
					{
						while (!operation.isDone)
						{
							await Awaitable.NextFrameAsync(options.Cancellation);
						}
					}
					catch (OperationCanceledException)
					{
						// 持ち主の無いインスタンスを残さない。止めた後も生成が終わることがあるので、終わるのを待って消す
						operation.Cancel();
						while (!operation.isDone)
						{
							await Awaitable.NextFrameAsync();
						}
						if (operation.Result != null)
						{
							foreach (var created in operation.Result)
							{
								if (created != null)
								{
									Object.Destroy(created);
								}
							}
						}
						throw;
					}
					// 生成の途中で親が破棄されたときなど、Unity が打ち切ると結果が空になる
					if (operation.Result == null || operation.Result.Length == 0 || operation.Result[0] == null)
					{
						throw new OperationCanceledException("The instantiation was cancelled by Unity: " + key);
					}
					instance = operation.Result[0];
				}
				s_Runtime?.Owners.Transfer(scope, instance);
				return instance;
			}
			finally
			{
				scope.Dispose();
			}
		}

		static async ValueTask<Scene> LoadScene(string key, LoadSceneMode mode, AssetLoadOptions options)
		{
			if (s_Resources != null && s_Resources.Contains(key))
			{
				throw new InvalidOperationException("Not a scene: " + key);
			}
			if (ResourcesOnly)
			{
				throw ResourcesOnlyKeyNotFound(key);
			}
			var runtime = Runtime;
			if (!runtime.TryGetEntry(key, out var entry))
			{
				throw KeyNotFound(runtime, key);
			}
			if (!entry.Bundle.Scene)
			{
				throw new InvalidOperationException("Not a scene: " + key);
			}
			if (!Application.isPlaying)
			{
				throw new InvalidOperationException("Scenes can be loaded only in Play mode: " + key);
			}
			var parameters = new LoadSceneParameters(mode);
			if (runtime.ReadsFromProject(entry, out var path))
			{
#if UNITY_EDITOR
				var editorOperation = UnityEditor.SceneManagement.EditorSceneManager.LoadSceneAsyncInPlayMode(path, parameters);
				var editorCancelled = await FinishSceneLoad(editorOperation, options.Cancellation);
				var editorScene = LastLoaded(path);
				await CloseIfCancelled(editorScene, mode, editorCancelled, options.Cancellation);
				return editorScene;
#endif
			}
			var refused = runtime.CheckDownload(entry, options);
			if (refused != null)
			{
				throw refused;
			}

			var scope = new AssetScope("LoadSceneAsync", key);
			try
			{
				var lease = runtime.Acquire(entry, scope, options);
				var signal = SignalRequest.Rent();
				runtime.Begin(signal, entry, null, lease, options);
				await signal.Task;
				var operation = SceneManager.LoadSceneAsync(entry.AssetName, parameters);
				if (operation == null)
				{
					var error = new InvalidOperationException("Cannot load the scene: " + entry.AssetName);
					runtime.RaiseError(AssetchelErrorKind.LoadAsset, key, error);
					throw error;
				}
				var cancelled = await FinishSceneLoad(operation, options.Cancellation);
				var scene = LastLoaded(entry.AssetName);
				// 閉じ終わるまで、保持はこの関数の持ち主（scope）が持つ
				await CloseIfCancelled(scene, mode, cancelled, options.Cancellation);
				var owner = runtime.RegisterScene(scene);
				runtime.Owners.Transfer(scope, owner);
				return scene;
			}
			finally
			{
				scope.Dispose();
			}
		}

		/// <summary>Unity のシーンの読み込みは途中で止められないので、最後まで待って取り消されたかだけを返す。</summary>
		static async ValueTask<bool> FinishSceneLoad(AsyncOperation operation, CancellationToken cancellation)
		{
			var cancelled = false;
			while (!operation.isDone)
			{
				await Awaitable.NextFrameAsync();
				cancelled |= cancellation.IsCancellationRequested;
			}
			return cancelled || cancellation.IsCancellationRequested;
		}

		/// <summary>Single で読んだシーンは閉じられない（最後の 1 つになる）ので、取り消しを無視する。</summary>
		static async ValueTask CloseIfCancelled(Scene scene, LoadSceneMode mode, bool cancelled, CancellationToken cancellation)
		{
			if (!cancelled || mode != LoadSceneMode.Additive)
			{
				return;
			}
			var unloading = SceneManager.UnloadSceneAsync(scene);
			if (unloading == null)
			{
				return;
			}
			while (!unloading.isDone)
			{
				await Awaitable.NextFrameAsync();
			}
			throw new OperationCanceledException(cancellation);
		}

		/// <summary>そのパスで最後に読み込まれたシーン。同じシーンを加算で 2 回読むと 2 つある。</summary>
		static Scene LastLoaded(string path)
		{
			for (var i = SceneManager.sceneCount - 1; i >= 0; i--)
			{
				var scene = SceneManager.GetSceneAt(i);
				if (scene.isLoaded && string.Equals(scene.path, path, StringComparison.OrdinalIgnoreCase))
				{
					return scene;
				}
			}
			return SceneManager.GetSceneByPath(path);
		}

		static async ValueTask<RawState> PrepareRaw(string key, object owner, AssetLoadOptions options)
		{
			RequireOwner(owner);
			if (ResourcesOnly)
			{
				throw ResourcesOnlyKeyNotFound(key);
			}
			var runtime = Runtime;
			if (!runtime.TryGetRaw(key, out var raw))
			{
				throw KeyNotFound(runtime, key);
			}
			if (runtime.WebMode)
			{
				return raw;
			}
			if (!runtime.IsRawLocal(raw) && !runtime.AllowsRawDownload(raw, options))
			{
				var error = new AssetNotDownloadedException(key, new[] { raw.FileName }, raw.Bytes);
				runtime.RaiseError(AssetchelErrorKind.NotDownloaded, key, error);
				throw error;
			}
			Log.Debug("load raw {0}, local {1}", key, runtime.IsRawLocal(raw));
			Func<bool> isOwnerAlive = () => IsOwnerAlive(owner);
			await runtime.WaitLocal(raw, options, isOwnerAlive);
			if (runtime.NeedsRawHashCheck(raw) && !await MatchesHash(runtime, raw))
			{
				var retry = runtime.AllowsRawDownload(raw, options);
				var mismatch = new AssetBundleLoadException(raw.Label, "MD5 mismatch");
				runtime.RaiseError(AssetchelErrorKind.OpenBundle, raw.Label, mismatch, willRetry: retry);
				runtime.DiscardLocal(raw);
				if (!retry)
				{
					throw mismatch;
				}
				await runtime.WaitLocal(raw, options, isOwnerAlive);
				if (!await MatchesHash(runtime, raw))
				{
					runtime.DiscardLocal(raw);
					throw new AssetBundleLoadException(raw.Label, "MD5 mismatch after redownload");
				}
			}
			if (!IsOwnerAlive(owner))
			{
				throw new OperationCanceledException("The owner was destroyed: " + key);
			}
			return raw;
		}

		static async ValueTask<bool> MatchesHash(AssetchelRuntime runtime, RawState raw)
		{
			var path = runtime.RawLocalPath(raw);
			var expected = raw.Info.Hash;
			bool matches;
			try
			{
				matches = await Task.Run(() => string.Equals(AssetchelMd5.OfFile(path), expected, StringComparison.OrdinalIgnoreCase));
			}
			catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
			{
				runtime.RaiseError(AssetchelErrorKind.Storage, raw.Label, error);
				throw;
			}
			if (matches)
			{
				runtime.MarkVerified(raw);
			}
			return matches;
		}

		static async ValueTask<byte[]> LoadRaw(string key, object owner, AssetLoadOptions options)
		{
			var raw = await PrepareRaw(key, owner, options);
			var runtime = Runtime;
			var crypto = raw.Encrypted ? runtime.RawCrypto(raw) : null;
			if (runtime.WebMode)
			{
				var info = new AssetchelRequestInfo(AssetchelRequestKind.Raw, raw.Package, raw.FileName, null, key);
				var url = runtime.RawUrl(raw);
				var fetch = new CatalogFetch(runtime, options, options.Cancellation, runtime.Tuning.DownloadErrors);
				var bytes = await FetchAsync(runtime, s_Setup, url, raw.Label, AssetchelErrorKind.Download, info, fetch,
					request => request.downloadHandler.data);
				return crypto == null ? bytes : await ReadRaw(runtime, raw, () => Decrypt(new MemoryStream(bytes), crypto), options.Cancellation);
			}
			var path = runtime.RawLocalPath(raw);
			if (IsUrl(path))
			{
				var builtin = await ReadBuiltinBytes(runtime, raw, path, options.Cancellation);
				return crypto == null ? builtin : await ReadRaw(runtime, raw, () => Decrypt(new MemoryStream(builtin), crypto), options.Cancellation);
			}
			return await ReadRaw(runtime, raw, () => crypto == null ? File.ReadAllBytes(path) : Decrypt(File.OpenRead(path), crypto), options.Cancellation);
		}

		static async ValueTask<T> ReadRaw<T>(AssetchelRuntime runtime, RawState raw, Func<T> read, CancellationToken cancellation)
		{
			try
			{
				return await Task.Run(read, cancellation);
			}
			catch (Exception error) when (!(error is OperationCanceledException))
			{
				runtime.RaiseError(error is IOException ? AssetchelErrorKind.Storage : AssetchelErrorKind.LoadAsset, raw.Label, error);
				throw;
			}
		}

		static async ValueTask<string> GetRawPath(string key, object owner, AssetLoadOptions options)
		{
			var raw = await PrepareRaw(key, owner, options);
			var runtime = Runtime;
			if (runtime.WebMode)
			{
				if (raw.Encrypted)
				{
					throw new NotSupportedException("WebMode cannot return a path for encrypted raw data: " + key);
				}
				return runtime.RawUrl(raw);
			}
			var path = runtime.RawLocalPath(raw);
			// APK の中（URL）はファイルとして渡せないので、暗号化していなくても一時の置き場に書き出す
			var builtinUrl = IsUrl(path);
			if (!raw.Encrypted && !builtinUrl)
			{
				runtime.HoldFile(raw, owner);
				return path;
			}
			var crypto = raw.Encrypted ? runtime.RawCrypto(raw) : null;
			var plain = Path.Combine(PlainFolder, raw.FileName);
			runtime.ReservePlain(plain);
			var held = false;
			try
			{
				if (!File.Exists(plain))
				{
					var builtin = builtinUrl ? await ReadBuiltinBytes(runtime, raw, path, options.Cancellation) : null;
					await ReadRaw(runtime, raw, () =>
					{
						Directory.CreateDirectory(Path.GetDirectoryName(plain));
						// 並行の呼び出しと書き先を分ける。先に置かれていれば、中身は同じなのでそれを使う
						var part = plain + "." + Guid.NewGuid().ToString("N") + ".part";
						var content = builtin == null ? Decrypt(File.OpenRead(path), crypto)
							: crypto == null ? builtin : Decrypt(new MemoryStream(builtin), crypto);
						File.WriteAllBytes(part, content);
						try
						{
							File.Move(part, plain);
						}
						catch (IOException) when (File.Exists(plain))
						{
							File.Delete(part);
						}
						return true;
					}, options.Cancellation);
				}
				if (!IsOwnerAlive(owner))
				{
					throw new OperationCanceledException("The owner was destroyed: " + key);
				}
				runtime.HoldPlain(raw, plain, owner);
				held = true;
				return plain;
			}
			finally
			{
				if (!held)
				{
					runtime.ReleasePlain(plain);
				}
			}
		}

		static byte[] Decrypt(Stream source, IAssetchelCrypto crypto)
		{
			using var stream = OpenDecrypting(source, crypto);
			using var memory = new MemoryStream((int)stream.Length);
			stream.CopyTo(memory);
			return memory.ToArray();
		}

		/// <summary>復号の口が投げたら、渡したストリームはこちらで閉じる。持ち主が居なくなり、ファイルを掴んだまま残るため。</summary>
		internal static Stream OpenDecrypting(Stream source, IAssetchelCrypto crypto)
		{
			try
			{
				return crypto.OpenRead(source);
			}
			catch
			{
				source.Dispose();
				throw;
			}
		}

		static ValueTask<T> LoadFromAssetDatabase<T>(AssetchelRuntime runtime, string key, string path) where T : Object
		{
#if UNITY_EDITOR
			var asset = UnityEditor.AssetDatabase.LoadAssetAtPath<T>(path);
			if (asset == null)
			{
				var error = new InvalidOperationException($"Not in the project ({typeof(T).Name}): {path}");
				runtime.RaiseError(AssetchelErrorKind.LoadAsset, key, error);
				return new ValueTask<T>(Task.FromException<T>(error));
			}
			return new ValueTask<T>(asset);
#else
			return new ValueTask<T>(Task.FromException<T>(new NotSupportedException("AssetDatabase is available only in the Editor")));
#endif
		}

		static ValueTask<T> LoadBuiltSynchronously<T>(AssetchelRuntime runtime, EntryInfo entry) where T : Object
		{
			try
			{
				return new ValueTask<T>((T)runtime.LoadBuiltSynchronously(entry, typeof(T)));
			}
			catch (Exception error)
			{
				runtime.RaiseError(AssetchelErrorKind.LoadAsset, entry.Key, error);
				return new ValueTask<T>(Task.FromException<T>(error));
			}
		}

		static ValueTask<AssetLoadResult<T>> Loaded<T>(ValueTask<T> loaded) where T : Object
		{
			return loaded.IsCompletedSuccessfully
				? new ValueTask<AssetLoadResult<T>>(new AssetLoadResult<T>(true, loaded.Result))
				: new ValueTask<AssetLoadResult<T>>(Task.FromException<AssetLoadResult<T>>(loaded.AsTask().Exception.InnerException));
		}

		static async ValueTask<(CatalogData Data, string Hash)> FetchCatalogAsync(
			AssetchelRuntime runtime, AssetchelSetup setup, string package, string remote, CatalogFetch fetch)
		{
			if (remote == null)
			{
				throw new FileNotFoundException($"Catalog not found: {package} (no local catalog and no remote URL)");
			}
			var hash = (await FetchTextAsync(runtime, setup, remote, package, package + ".version", AssetchelRequestKind.Version, fetch)).Trim();
			var json = await FetchTextAsync(runtime, setup, remote, package, CatalogRegistry.CatalogFileName(package, hash), AssetchelRequestKind.Catalog, fetch);
			// 目録は大きくなりうるので、メインスレッドの外で読み書きする。
			// 書けなくても、取った目録で続ける（次の起動でまた取る）
			var (data, writeError) = await Task.Run(() =>
			{
				var parsed = CatalogData.Parse(json);
				if (string.IsNullOrEmpty(setup.CacheRoot))
				{
					return (parsed, (Exception)null);
				}
				try
				{
					Directory.CreateDirectory(setup.CacheRoot);
					// 途中で落ちても、書きかけの中身が正しい名前で残らないようにする
					CatalogRegistry.WriteReplacing(Path.Combine(setup.CacheRoot, CatalogRegistry.CatalogFileName(package, hash)), json);
					CatalogRegistry.WriteReplacing(Path.Combine(setup.CacheRoot, package + ".version"), hash);
					return (parsed, (Exception)null);
				}
				catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
				{
					return (parsed, exception);
				}
			});
			if (writeError != null)
			{
				runtime.RaiseError(AssetchelErrorKind.Storage, package, writeError);
			}
			return (data, hash);
		}

		readonly struct CatalogFetch
		{
			public CatalogFetch(AssetchelRuntime runtime, in AssetLoadOptions options, CancellationToken cancellation)
				: this(runtime, options, cancellation, runtime.Tuning.CatalogErrors)
			{
			}

			public CatalogFetch(AssetchelRuntime runtime, in AssetLoadOptions options, CancellationToken cancellation, AssetErrorHandling defaultHandling)
			{
				var tuning = runtime.Tuning;
				Handling = options.ErrorHandling == AssetErrorHandling.Default ? defaultHandling : options.ErrorHandling;
				Retry = options.Retry ?? tuning.Retry;
				Cancellation = cancellation;
			}

			public AssetErrorHandling Handling { get; }
			public AssetRetryOptions Retry { get; }
			public CancellationToken Cancellation { get; }
		}

		static ValueTask<string> FetchTextAsync(
			AssetchelRuntime runtime, AssetchelSetup setup, string remote, string package, string fileName, AssetchelRequestKind kind, CatalogFetch fetch)
		{
			return FetchAsync(runtime, setup, remote + "/" + fileName, package, AssetchelErrorKind.Catalog,
				new AssetchelRequestInfo(kind, package, fileName, null, null), fetch, request => request.downloadHandler.text);
		}

		/// <summary>
		/// 目録と、WebMode の生データの取得。核のフレームの処理に乗らないので、再試行・問い合わせ・未接続の待ちをここで回す。
		/// </summary>
		static async ValueTask<T> FetchAsync<T>(AssetchelRuntime runtime, AssetchelSetup setup, string url, string subject, AssetchelErrorKind errorKind,
			AssetchelRequestInfo info, CatalogFetch fetch, Func<UnityWebRequest, T> read)
		{
			Log.Debug("fetch {0}: {1}", info.Kind, url);
			var cancellation = fetch.Cancellation;
			var random = new System.Random();
			var attempts = 0;
			var rounds = 0;
			while (true)
			{
				string error;
				long code;
				string retryAfter;
				UnityWebRequest.Result result;
				using (var request = UnityWebRequest.Get(url))
				{
					setup?.Prepare(request, info);
					var operation = request.SendWebRequest();
					var lastBytes = 0ul;
					var lastProgressAt = Time.realtimeSinceStartupAsDouble;
					while (!operation.isDone)
					{
						await Awaitable.NextFrameAsync(cancellation);
						var now = Time.realtimeSinceStartupAsDouble;
						if (request.downloadedBytes != lastBytes)
						{
							lastBytes = request.downloadedBytes;
							lastProgressAt = now;
							continue;
						}
						var timeout = fetch.Retry.TimeoutSeconds;
						if (timeout > 0 && now - lastProgressAt > timeout && !operation.isDone)
						{
							request.Abort();
						}
					}
					var injectedDelay = runtime.InjectedDelay(url);
					if (injectedDelay > 0)
					{
						await WaitSeconds(injectedDelay, cancellation);
					}
					var injected = runtime.InjectFailure(url, out var forced);
					if (!injected && request.result == UnityWebRequest.Result.Success)
					{
						return read(request);
					}
					error = injected ? "failed by fault injection" : request.error;
					code = injected ? forced : request.responseCode;
					retryAfter = injected ? null : request.GetResponseHeader("Retry-After");
					result = injected ? UnityWebRequest.Result.ProtocolError : request.result;
				}

				var outcome = RetryRule.Decide(true, code, retryAfter, runtime.IsOffline, fetch.Handling, fetch.Retry, ref attempts, rounds,
					runtime.RetryHandler != null, s_ErrorHandler != null, true, random);
				var exception = new IOException(errorKind == AssetchelErrorKind.Catalog
					? $"Cannot download the catalog ({error}): {url}"
					: $"Download failed ({error}): {url}");
				var report = new AssetchelError
				{
					Kind = errorKind,
					Subject = subject,
					Url = url,
					Attempt = outcome.Attempt,
					ResponseCode = code,
					Exception = exception,
					WillRetry = outcome.WillRetry,
					Offline = outcome.Offline,
					RequestResult = result,
				};
				runtime.Report(report);
				if (outcome.Implicit)
				{
					if (outcome.Offline)
					{
						while (runtime.IsOffline)
						{
							await Awaitable.NextFrameAsync(cancellation);
						}
					}
					else
					{
						await WaitSeconds(outcome.Delay, cancellation);
					}
					continue;
				}
				if (outcome.Explicit)
				{
					// 初期化の途中は核のフレームの処理が動いていないので、返事そのものを待つ
					if (!await runtime.JoinRetry(null, null, report).WaitAnswer(cancellation))
					{
						throw exception;
					}
					rounds++;
					attempts = 0;
					await WaitSeconds(outcome.Delay, cancellation);
					continue;
				}
				if (outcome.Ask && await s_ErrorHandler(report))
				{
					attempts = 0;
					rounds = 0;
					continue;
				}
				throw exception;
			}
		}

		static async ValueTask WaitSeconds(double seconds, CancellationToken cancellation = default)
		{
			var until = Time.realtimeSinceStartupAsDouble + seconds;
			while (Time.realtimeSinceStartupAsDouble < until)
			{
				await Awaitable.NextFrameAsync(cancellation);
			}
		}

		/// <summary>閉じている途中のものを含む。</summary>
		public static int OpenBundleCount => Runtime.OpenBundleCount;

		/// <summary>Play モード中に、読み込み済みとしてシーン上で参照を持っているアセットの数。</summary>
		public static int AnchoredCount => Runtime.AnchoredCount;

		/// <summary>テストからフレームの処理を直接呼ぶのに使う。</summary>
		internal static AssetchelRuntime CurrentRuntime => s_Runtime;

		public static int LeaseCount => Runtime.Owners.LeaseCount;

		/// <summary>これまでに開いたバンドルの延べ数。</summary>
		public static int BundlesOpened => Runtime.BundlesOpened;

		/// <summary>これまでに Unity に読み込ませた延べ数。合流と読み込み済みの表で減る。</summary>
		public static int AssetsRead => Runtime.AssetsRead;

		/// <summary>これまでに取得したバンドルの延べ数。</summary>
		public static int BundlesDownloaded => Runtime.BundlesDownloaded;

		public static IEnumerable<string> Packages
		{
			get
			{
				foreach (var package in Runtime.Registry.Packages)
				{
					yield return package.Name;
				}
			}
		}

		/// <summary>生きている保持の一覧（キーと持ち主）。</summary>
		public static string DescribeLeases()
		{
			var text = new StringBuilder();
			Runtime.Owners.Describe(text);
			return text.ToString();
		}
	}
}