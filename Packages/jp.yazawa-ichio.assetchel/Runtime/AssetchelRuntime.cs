using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Assetchel.Logger;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Assetchel
{
	/// <summary>
	/// 実行時の核。利用側の続きは <see cref="Tick"/> の引き渡しと止める処理の最後でだけ呼び、核の途中に割り込ませない。
	/// </summary>
	internal sealed partial class AssetchelRuntime
	{
		internal sealed class CancelTicket
		{
			public AssetchelRuntime Runtime;
			public Request Request;
			public int Generation;

			/// <summary>Tick での処理を待っている。このときプールへ戻すのは取り消しの処理の側。</summary>
			public bool Queued;
		}

		struct Delivery
		{
			public Request Request;
			public Object Asset;
			public Exception Error;

			/// <summary>要求ではなく、ファイルを待っている処理を呼ぶとき。</summary>
			public Action<Exception> Callback;
		}

		/// <summary><see cref="Slot"/> は <see cref="RuntimeAssetchel"/> の中の位置（無ければ -1）。</summary>
		struct CachedAsset
		{
			public Object Asset;
			public int Slot;
		}

		static readonly Action<object> s_OnCancel = state =>
		{
			var ticket = (CancelTicket)state;
			ticket.Runtime.RequestCancel(ticket);
		};

		readonly CatalogRegistry m_Registry = new CatalogRegistry();
		readonly AssetchelSetup m_Setup;
		readonly List<BundleState> m_Bundles = new List<BundleState>();
		readonly Dictionary<RawInfo, RawState> m_Raws = new Dictionary<RawInfo, RawState>();
		readonly Dictionary<string, string> m_Variants = new Dictionary<string, string>(StringComparer.Ordinal);
		readonly OwnerRegistry m_Owners;
		readonly Dictionary<(EntryInfo, Type), AssetJob> m_Jobs = new Dictionary<(EntryInfo, Type), AssetJob>();
		readonly Dictionary<(EntryInfo, Type), CachedAsset> m_Cache = new Dictionary<(EntryInfo, Type), CachedAsset>();
		readonly List<(EntryInfo, Type)> m_AnchorKeys = new List<(EntryInfo, Type)>();
		readonly List<Delivery> m_Deliveries = new List<Delivery>();

		/// <summary>続きの中から入れ子で渡しても、同じものを二度渡さないよう共有する。</summary>
		int m_DeliveryHead;
		int m_DeliverDepth;

		/// <summary>Tick の途中で止められたら、残りの処理をしない。</summary>
		bool m_Stopped;
		readonly object m_CancelGate = new object();
		readonly Stack<CancelTicket> m_TicketPool = new Stack<CancelTicket>();
		readonly Stack<AssetJob> m_JobPool = new Stack<AssetJob>();
		readonly Stack<Lease> m_LeasePool = new Stack<Lease>();
		readonly Dictionary<Scene, SceneOwner> m_SceneOwners = new Dictionary<Scene, SceneOwner>();
		List<CancelTicket> m_Cancelled = new List<CancelTicket>();
		List<CancelTicket> m_CancelledBack = new List<CancelTicket>();
		List<AssetJob> m_ScratchJobs = new List<AssetJob>();
		BundleState m_CloseWaitFirst;
		BundleState m_CloseWaitLast;
		RuntimeAssetchel m_Anchor;
#if UNITY_EDITOR
		readonly IAssetchelEditorHook m_EditorHook = AssetLoader.EditorHook;
#endif

		readonly Stage<FileState> m_DownloadStage;
		readonly Stage<BundleState> m_OpenStage;
		readonly Stage<AssetJob> m_ReadStage;
		readonly Stage<BundleState> m_CloseStage;

		readonly Action<FileState> m_OnDownloaded;
		readonly Action<BundleState> m_OnOpened;
		readonly Action<AssetJob> m_OnRead;
		readonly Action<BundleState> m_OnClosed;
		readonly Func<FileState, bool> m_StartDownload;
		readonly Func<FileState, bool> m_CanStartDownload;
		readonly Func<BundleState, bool> m_StartOpen;
		readonly Func<AssetJob, bool> m_StartRead;
		readonly Func<BundleState, bool> m_StartClose;
		readonly Func<FileState, bool> m_IsDownloadDone;
		readonly Func<BundleState, bool> m_IsOpenDone;
		readonly Func<AssetJob, bool> m_IsReadDone;
		readonly Func<BundleState, bool> m_IsCloseDone;

		public AssetchelRuntime(AssetchelSetup setup, HashSet<string> cachedFiles)
		{
			m_Setup = setup;
			Tuning = setup.Tuning ?? (setup.Config != null ? setup.Config.Resolve() : AssetchelTuning.Default);
			m_Owners = new OwnerRegistry(OnLeaseReleasedByOwner);
			m_CachedFiles = cachedFiles;
			WebMode = setup.WebMode ?? Application.platform == RuntimePlatform.WebGLPlayer;

			m_DownloadStage = new Stage<FileState>(file => file.Priority, OnDownloadError);
			m_OpenStage = new Stage<BundleState>(bundle => bundle.Priority, OnOpenError);
			m_ReadStage = new Stage<AssetJob>(job => job.Priority, OnReadError);
			m_CloseStage = new Stage<BundleState>(_ => 0, OnCloseError);
			m_OnDownloaded = OnDownloaded;
			m_OnOpened = OnOpened;
			m_OnRead = OnRead;
			m_OnClosed = OnClosed;
			m_StartDownload = StartDownload;
			m_CanStartDownload = CanStartDownload;
			m_StartOpen = StartOpen;
			m_StartRead = StartRead;
			m_StartClose = StartClose;
			m_IsDownloadDone = IsDownloadDone;
			m_IsOpenDone = IsOpenDone;
			m_IsReadDone = job => job.Operation.isDone;
			m_IsCloseDone = bundle => bundle.CloseRequest.isDone;
			SceneManager.sceneUnloaded += OnSceneUnloaded;
		}

		public AssetchelTuning Tuning { get; set; }
		public AssetchelSetup Setup => m_Setup;
		public CatalogRegistry Registry => m_Registry;
		public OwnerRegistry Owners => m_Owners;
		public Dictionary<string, string> Variants => m_Variants;

		/// <summary>ファイルを手元に置かず、URL から直接開く（WebGL）。</summary>
		public bool WebMode { get; }

		public Action<AssetchelError> OnError;

		public Func<AssetchelError, ValueTask<bool>> ErrorHandler;

		public Action<AssetchelRetryRequest> RetryHandler;

		public bool IsOffline =>
#if UNITY_EDITOR || DEVELOPMENT_BUILD
			DevelopmentFaults != null && DevelopmentFaults.Offline ||
#endif
			Application.internetReachability == NetworkReachability.NotReachable;

		public AssetchelDevelopmentFaults DevelopmentFaults;

		public bool InjectFailure(string url, out long code)
		{
#if UNITY_EDITOR || DEVELOPMENT_BUILD
			if (DevelopmentFaults != null && DevelopmentFaults.Applies(url) && DevelopmentFaults.DownloadFailureRate > 0 && m_Random.NextDouble() < DevelopmentFaults.DownloadFailureRate)
			{
				code = DevelopmentFaults.ForcedStatus;
				return true;
			}
#endif
			code = 0;
			return false;
		}

		public double InjectedDelay(string url)
		{
#if UNITY_EDITOR || DEVELOPMENT_BUILD
			if (DevelopmentFaults != null && DevelopmentFaults.Applies(url))
			{
				return Math.Max(0, DevelopmentFaults.DelaySeconds);
			}
#endif
			return 0;
		}

		void InjectTruncation(string url, string path)
		{
#if UNITY_EDITOR || DEVELOPMENT_BUILD
			if (DevelopmentFaults != null && DevelopmentFaults.TruncateBytes > 0 && DevelopmentFaults.Applies(url) && File.Exists(path))
			{
				using var stream = new FileStream(path, FileMode.Open, FileAccess.Write);
				stream.SetLength(Math.Min(stream.Length, DevelopmentFaults.TruncateBytes));
			}
#endif
		}

		public int BundlesOpened { get; private set; }
		public int AssetsRead { get; private set; }
		public int BundlesDownloaded { get; private set; }

		public int AnchoredCount => m_Anchor != null ? m_Anchor.Assets.Count : 0;

		public int OpenBundleCount
		{
			get
			{
				var count = 0;
				foreach (var bundle in m_Bundles)
				{
					if (bundle != null && (bundle.Status == BundleStatus.Open || bundle.Status == BundleStatus.Closing))
					{
						count++;
					}
				}
				return count;
			}
		}

		public bool UsesAssetDatabase
		{
			get
			{
#if UNITY_EDITOR
				return !Application.isPlaying || (m_EditorHook?.UseAssetDatabaseInPlayMode ?? true);
#else
				return false;
#endif
			}
		}

		public bool ReadsFromProject(EntryInfo entry, out string path)
		{
			path = null;
#if UNITY_EDITOR
			if (!UsesAssetDatabase || ReadsBuiltInEditor(entry.Package))
			{
				return false;
			}
			path = string.IsNullOrEmpty(entry.Guid) ? entry.AssetName : UnityEditor.AssetDatabase.GUIDToAssetPath(entry.Guid);
			return !string.IsNullOrEmpty(path)
				&& !string.IsNullOrEmpty(UnityEditor.AssetDatabase.AssetPathToGUID(path, UnityEditor.AssetPathToGUIDOptions.OnlyExistingAssets));
#else
			return false;
#endif
		}

#if UNITY_EDITOR
		/// <summary>AssetDatabase から読むときでも、このパッケージは焼いたものから読むか。</summary>
		public bool ReadsBuiltInEditor(string package)
		{
			return m_EditorHook != null && m_EditorHook.ReadsBuilt(package);
		}
#endif

		/// <summary>Play モード外では焼いたものを同期で開く。数えず、閉じるのは Editor 側に任せる。</summary>
		public bool ReadsBuiltSynchronously
		{
			get
			{
#if UNITY_EDITOR
				return !Application.isPlaying;
#else
				return false;
#endif
			}
		}

		public Object LoadBuiltSynchronously(EntryInfo entry, Type type)
		{
#if UNITY_EDITOR
			if (WebMode)
			{
				throw new NotSupportedException("WebMode cannot read built bundles outside Play mode: " + entry.Key);
			}
			var missing = new List<string>();
			long bytes = 0;
			foreach (var state in StatesOf(entry.Bundle))
			{
				if (state.Status == BundleStatus.Missing || state.Status == BundleStatus.Downloading)
				{
					missing.Add(state.Info.Name);
					bytes += state.Bytes;
				}
			}
			if (missing.Count > 0)
			{
				throw new AssetNotDownloadedException(entry.Key, missing, bytes);
			}
			AssetBundle main = null;
			foreach (var state in StatesOf(entry.Bundle))
			{
				var bundle = EditorBundleCache.Open(LocalPath(state), state.Encrypted ? RequireCrypto(state.Package) : null, this);
				main ??= bundle;
			}
			var asset = main.LoadAsset(entry.AssetName, type);
			if (asset == null)
			{
				throw new AssetBundleLoadException(entry.Bundle.Name, $"Cannot load {entry.Key} as {type.Name}");
			}
			return asset;
#else
			throw new NotSupportedException("Editor only");
#endif
		}

		public void RaiseError(AssetchelErrorKind kind, string subject, Exception exception, string url = null, int attempt = 1, long code = 0, bool willRetry = false,
			bool offline = false, UnityWebRequest.Result? result = null)
		{
			var error = new AssetchelError
			{
				Kind = kind,
				Subject = subject,
				Exception = exception,
				Url = url,
				Attempt = attempt,
				ResponseCode = code,
				WillRetry = willRetry,
				Offline = offline,
				RequestResult = result,
			};
			if (kind == AssetchelErrorKind.Download || kind == AssetchelErrorKind.Storage)
			{
				error.FreeStorageBytes = FreeStorageBytes(kind, subject);
			}
			Report(error);
		}

		/// <summary>取得した置き場がある領域の空き容量。取れなければ null。エラーのときだけ呼ぶ。</summary>
		public long? FreeStorageBytes(AssetchelErrorKind kind, string subject)
		{
			var root = m_Setup.CacheRoot;
			if (string.IsNullOrEmpty(root))
			{
				return null;
			}
			try
			{
				if (m_Setup.FreeStorageProvider != null)
				{
					return m_Setup.FreeStorageProvider(new AssetchelStorageQuery(root, kind, subject));
				}
#if UNITY_ANDROID && !UNITY_EDITOR
				using var stat = new AndroidJavaObject("android.os.StatFs", root);
				return stat.Call<long>("getAvailableBytes");
#elif UNITY_IOS && !UNITY_EDITOR
				return null;
#elif UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
				// IL2CPP は DriveInfo の空き容量を取れないので、OS に直に聞く
				if (!GetDiskFreeSpaceExW(Path.GetPathRoot(Path.GetFullPath(root)), out var available, out _, out _))
				{
					throw new IOException("GetDiskFreeSpaceEx failed: " + Marshal.GetLastWin32Error());
				}
				return (long)available;
#else
				return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))).AvailableFreeSpace;
#endif
			}
			catch (Exception exception)
			{
				Log.Warning("cannot get the free storage: {0}", exception.Message);
				return null;
			}
		}

#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
		[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		static extern bool GetDiskFreeSpaceExW(string directoryName, out ulong freeBytesAvailable, out ulong totalBytes, out ulong totalFreeBytes);
#endif

		public void Report(AssetchelError error)
		{
			if (error.WillRetry)
			{
				Log.Warning("{0} error, will retry: {1} (attempt {2}, code {3}, {4}): {5}", error.Kind, error.Subject, error.Attempt, error.ResponseCode, error.Url, error.Exception?.Message);
			}
			else
			{
				Log.Error("{0} error: {1} (attempt {2}, code {3}, {4}): {5}", error.Kind, error.Subject, error.Attempt, error.ResponseCode, error.Url, error.Exception?.Message);
			}
			try
			{
				OnError?.Invoke(error);
			}
			catch (Exception handlerException)
			{
				Log.Error("{0}", handlerException);
			}
		}

		/// <summary>始められなかった核を捨てる。</summary>
		public void Discard()
		{
			SceneManager.sceneUnloaded -= OnSceneUnloaded;
		}

		public void SetVariant(string name, string value)
		{
			Log.Debug("variant {0} = {1}", name, value ?? "(none)");
			if (value == null)
			{
				m_Variants.Remove(name);
			}
			else
			{
				m_Variants[name] = value;
			}
		}

		public bool TryGetEntry(string key, out EntryInfo entry)
		{
			return m_Registry.TryResolve(key, m_Variants, out entry);
		}

		/// <summary>先頭が主バンドルで、残りが依存。</summary>
		BundleState[] StatesOf(BundleInfo info)
		{
			var states = info.States;
			if (states != null)
			{
				return states;
			}
			var dependencies = info.Dependencies;
			states = new BundleState[dependencies.Length + 1];
			states[0] = m_Bundles[info.Index];
			for (var i = 0; i < dependencies.Length; i++)
			{
				states[i + 1] = m_Bundles[dependencies[i].Index];
			}
			info.States = states;
			return states;
		}

		public bool IsLocal(EntryInfo entry)
		{
			if (WebMode)
			{
				return false;
			}
			foreach (var state in StatesOf(entry.Bundle))
			{
				// 同梱から写すものは、まだ写していなくても手元にある扱い
				if ((state.Status == BundleStatus.Missing || state.Status == BundleStatus.Downloading) && state.CopyFrom == null)
				{
					return false;
				}
			}
			return true;
		}

		bool AllowsDownload(in AssetLoadOptions options, string package)
		{
			if (RemoteFor(package) == null)
			{
				return false;
			}
			return options.DownloadOnLoad switch
			{
				AssetDownloadOnLoad.Allow => true,
				AssetDownloadOnLoad.Deny => false,
				_ => Tuning.DownloadOnLoad,
			};
		}

		DownloadPolicy PolicyFor(in AssetLoadOptions options)
		{
			return new DownloadPolicy
			{
				Handling = options.ErrorHandling == AssetErrorHandling.Default ? Tuning.DownloadErrors : options.ErrorHandling,
				OpenHandling = options.ErrorHandling == AssetErrorHandling.Default ? Tuning.OpenErrors : options.ErrorHandling,
				Retry = options.Retry ?? Tuning.Retry,
			};
		}

		/// <summary>手元に無いバンドルがあり、取得を許さないなら失敗の理由を返す。</summary>
		public Exception CheckDownload(EntryInfo entry, in AssetLoadOptions options)
		{
			if (WebMode || IsLocal(entry) || AllowsDownload(options, entry.Package))
			{
				return null;
			}
			var names = new List<string>();
			long bytes = 0;
			foreach (var state in StatesOf(entry.Bundle))
			{
				if (state.Status == BundleStatus.Missing || state.Status == BundleStatus.Downloading)
				{
					names.Add(state.Info.Name);
					bytes += state.Bytes;
				}
			}
			var error = new AssetNotDownloadedException(entry.Key, names, bytes);
			RaiseError(AssetchelErrorKind.NotDownloaded, entry.Key, error);
			return error;
		}

		public Lease Acquire(EntryInfo entry, object owner, in AssetLoadOptions options)
		{
			var bundles = StatesOf(entry.Bundle);
			var keep = (options.UnloadObjects == AssetUnloadObjects.Default ? Tuning.UnloadObjects : options.UnloadObjects)
				== AssetUnloadObjects.Keep;
			var scope = options.UnloadScope == AssetUnloadScope.Default ? Tuning.UnloadScope : options.UnloadScope;
			// BundleOnly のとき、依存は読み込みごとの指定ではなく全体の既定に従う
			var keepDependencies = scope == AssetUnloadScope.IncludeDependencies ? keep : Tuning.UnloadObjects == AssetUnloadObjects.Keep;
			var policy = PolicyFor(options);
			for (var i = 0; i < bundles.Length; i++)
			{
				var bundle = bundles[i];
				bundle.RefCount++;
				Log.Trace("ref+ {0} = {1} ({2})", bundle.Label, bundle.RefCount, entry.Key);
				if (bundle.InCloseWait)
				{
					RemoveCloseWait(bundle);
				}
				else if (bundle.Status == BundleStatus.Open && m_CloseStage.RemovePending(bundle))
				{
					// 閉じる段で順番を待っていた。残すと、次に手放したときに猶予を待たずに閉じてしまう
					bundle.Queued = false;
				}
				if (i == 0 ? keep : keepDependencies)
				{
					bundle.KeepObjects = true;
				}
				if (!bundle.HasPolicy)
				{
					bundle.Policy = policy;
					bundle.HasPolicy = true;
				}
			}
			var lease = m_LeasePool.Count > 0 ? m_LeasePool.Pop() : new Lease();
			lease.Bundles = bundles;
			lease.Owner = owner;
			lease.Key = entry.Key;
			m_Owners.Add(owner, lease);
			Log.Trace("lease {0} by {1}", entry.Key, owner);
			return lease;
		}

		void ReturnLease(Lease lease)
		{
			lease.Generation++;
			lease.Bundles = null;
			lease.Owner = null;
			lease.Key = null;
			lease.Pending = null;
			lease.PlainPath = null;
			lease.HeldFile = null;
			lease.Released = false;
			m_LeasePool.Push(lease);
		}

		/// <summary>
		/// 復号した平文の使い手の数。生データの状態は更新やパッケージの入れ替えで作り直されるが、平文のパスは名前とハッシュで決まり
		/// 新旧の状態で同じになるので、パスごとに数える。
		/// </summary>
		readonly Dictionary<string, int> m_PlainUsers = new Dictionary<string, int>(StringComparer.Ordinal);

		/// <summary>パスを渡した、取得した置き場の生データ。掃除で消さない。</summary>
		readonly Dictionary<string, int> m_HeldFiles = new Dictionary<string, int>(StringComparer.Ordinal);

		/// <summary>平文を書き出す前に使い手を 1 つ数えておく。書き出しを待つ間に、ほかの使い手が手放して消すことがないように。</summary>
		public void ReservePlain(string plain)
		{
			m_PlainUsers.TryGetValue(plain, out var users);
			m_PlainUsers[plain] = users + 1;
		}

		/// <summary>使い手が 0 になったら消す。</summary>
		public void ReleasePlain(string plain)
		{
			if (!m_PlainUsers.TryGetValue(plain, out var users))
			{
				return;
			}
			if (users > 1)
			{
				m_PlainUsers[plain] = users - 1;
				return;
			}
			m_PlainUsers.Remove(plain);
			try
			{
				if (File.Exists(plain))
				{
					File.Delete(plain);
					Log.Trace("deleted decrypted raw {0}", plain);
				}
			}
			catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
			{
				// 再生中などで掴まれている。次の初期化か終了で消す
				Log.Warning("cannot delete the decrypted file yet: {0}", exception.Message);
			}
		}

		/// <summary><see cref="ReservePlain"/> で数えた分を、持ち主の保持に移す。</summary>
		public void HoldPlain(RawState raw, string plain, object owner)
		{
			var lease = RentRawLease(raw, owner);
			lease.PlainPath = plain;
			m_Owners.Add(owner, lease);
			Log.Trace("hold decrypted raw:{0} by {1}", raw.Info.Key, owner);
		}

		/// <summary>取得した置き場のパスを渡すとき。持たれている間は掃除で消さない。</summary>
		public void HoldFile(RawState raw, object owner)
		{
			var lease = RentRawLease(raw, owner);
			lease.HeldFile = raw.FileName;
			m_HeldFiles.TryGetValue(raw.FileName, out var users);
			m_HeldFiles[raw.FileName] = users + 1;
			m_Owners.Add(owner, lease);
		}

		public bool IsFileHeld(string fileName) => m_HeldFiles.ContainsKey(fileName);

		Lease RentRawLease(RawState raw, object owner)
		{
			var lease = m_LeasePool.Count > 0 ? m_LeasePool.Pop() : new Lease();
			lease.Bundles = Array.Empty<BundleState>();
			lease.Owner = owner;
			lease.Key = raw.Info.Key;
			return lease;
		}

		/// <summary>主バンドルと依存が全部開いているときだけ当たる。</summary>
		public bool TryGetLoaded(EntryInfo entry, Type type, out Object asset)
		{
			asset = null;
			var states = StatesOf(entry.Bundle);
			if (states[0].Status != BundleStatus.Open)
			{
				return false;
			}
			if (m_Cache.TryGetValue((entry, type), out var cached))
			{
				asset = cached.Asset;
			}
			else if (m_Cache.TryGetValue((entry, typeof(Object)), out cached) && type.IsInstanceOfType(cached.Asset))
			{
				asset = cached.Asset;
			}
			if (asset == null)
			{
				return false;
			}
			foreach (var state in states)
			{
				if (state.Status != BundleStatus.Open)
				{
					return false;
				}
			}
			return true;
		}

		/// <summary><paramref name="type"/> が null ならバンドルを開くところまで。</summary>
		public void Begin(Request request, EntryInfo entry, Type type, Lease lease, in AssetLoadOptions options)
		{
			request.Lease = lease;
			request.Priority = options.Priority;
			lease.Pending = request;

			var jobType = type ?? typeof(SceneOwner);
			var created = false;
			if (!m_Jobs.TryGetValue((entry, jobType), out var job))
			{
				job = m_JobPool.Count > 0 ? m_JobPool.Pop() : new AssetJob();
				job.Entry = entry;
				job.Type = type;
				job.Bundles = lease.Bundles;
				job.Priority = options.Priority;
				m_Jobs.Add((entry, jobType), job);
				created = true;
			}
			request.Job = job;
			job.Requests.Add(request);
			if (created)
			{
				Log.Debug("load {0} ({1}), priority {2}", entry.Key, (object)type ?? "scene", options.Priority);
			}
			else
			{
				Log.Trace("join {0}, requests {1}", entry.Key, job.Requests.Count);
			}
			if (options.Priority > job.Priority)
			{
				job.Priority = options.Priority;
				m_ReadStage.Reprioritize(job);
			}

			if (created)
			{
				foreach (var bundle in job.Bundles)
				{
					if (Ensure(bundle, job))
					{
						job.PendingBundles++;
					}
				}
				if (job.PendingBundles == 0)
				{
					EnqueueRead(job);
				}
			}
			else
			{
				foreach (var bundle in job.Bundles)
				{
					RaisePriority(bundle, job.Priority);
				}
			}

			if (options.Cancellation.CanBeCanceled)
			{
				CancelTicket ticket;
				lock (m_CancelGate)
				{
					ticket = m_TicketPool.Count > 0 ? m_TicketPool.Pop() : new CancelTicket { Runtime = this };
				}
				ticket.Request = request;
				ticket.Generation = request.Generation;
				request.Ticket = ticket;
				request.Cancellation = options.Cancellation.Register(s_OnCancel, ticket);
			}
		}

		/// <summary>バンドルが開くまでを段に並べる。開いていれば false。</summary>
		bool Ensure(BundleState bundle, AssetJob job)
		{
			RaisePriority(bundle, job.Priority);
			switch (bundle.Status)
			{
				case BundleStatus.Open:
					return false;
				case BundleStatus.Missing:
					EnqueueDownload(bundle);
					break;
				case BundleStatus.Local:
					EnqueueOpen(bundle);
					break;
			}
			// Downloading / Opening / Closing は、終わったときに Waiting を見て続きを決める
			bundle.Waiting.Add(job);
			return true;
		}

		void RaisePriority(FileState file, int priority)
		{
			if (file.HasPriority && priority <= file.Priority)
			{
				return;
			}
			file.Priority = priority;
			file.HasPriority = true;
			Log.Trace("priority {0} = {1}", file.Label, priority);
			if (m_DownloadStage.IsPending(file))
			{
				m_DownloadStage.Reprioritize(file);
			}
			else if (file is BundleState bundle && m_OpenStage.IsPending(bundle))
			{
				m_OpenStage.Reprioritize(bundle);
			}
		}

		void EnqueueOpen(BundleState bundle)
		{
			if (!bundle.Queued)
			{
				bundle.Queued = true;
				m_OpenStage.Enqueue(bundle);
				Log.Trace("queue open {0}", bundle.Label);
			}
		}

		void EnqueueRead(AssetJob job)
		{
			if (job.Type == null)
			{
				// シーンはバンドルが開けば終わり。読む段は通らない
				CompleteJob(job, null, null);
				return;
			}
			if (job.Queued)
			{
				return;
			}
			job.Queued = true;
			m_ReadStage.Enqueue(job);
			Log.Trace("queue read {0} ({1})", job.Entry.Key, job.Type);
		}

		void ReturnJob(AssetJob job)
		{
			job.Reset();
			m_JobPool.Push(job);
		}

		/// <summary>取り消しの通知は別スレッドから来ることがあるので、ここで溜めて Tick で処理する。</summary>
		void RequestCancel(CancelTicket ticket)
		{
			lock (m_CancelGate)
			{
				ticket.Queued = true;
				m_Cancelled.Add(ticket);
			}
		}

		/// <summary>登録を外した後に呼ぶ。</summary>
		void RecycleTicket(Request request)
		{
			var ticket = request.Ticket;
			if (ticket == null)
			{
				return;
			}
			request.Ticket = null;
			lock (m_CancelGate)
			{
				if (!ticket.Queued)
				{
					ticket.Request = null;
					m_TicketPool.Push(ticket);
				}
			}
		}

		void Cancel(Request request, Exception reason)
		{
			var job = request.Job;
			if (job == null || request.Lease == null || request.Lease.Pending != request)
			{
				return;
			}
			Log.Debug("cancel {0}: {1}", request.Lease.Key, reason.Message);
			job.Requests.Remove(request);
			if (job.Requests.Count == 0)
			{
				Abandon(job);
			}
			var lease = request.Lease;
			var bundles = lease.Bundles;
			lease.Pending = null;
			m_Owners.Remove(lease);
			ReleaseBundles(lease);
			foreach (var bundle in bundles)
			{
				AbortUnwanted(bundle);
				ForgetPolicyIfUnwanted(bundle);
			}
			m_Deliveries.Add(new Delivery { Request = request, Error = reason });
		}

		/// <summary>始まっている Unity の処理と違い、取得は途中で止められる。</summary>
		void AbortUnwanted(FileState file)
		{
			if (file.Download == null || file.Download.isDone || file.HasWaiters)
			{
				return;
			}
			Log.Debug("abort download {0}: no one waits", file.Label);
			file.AbortedByCancel = true;
			file.Download.Abort();
		}

		/// <summary>失敗や取り消しで終わった読み込みの規則が、後の読み込みに残らないようにする。</summary>
		static void ForgetPolicyIfUnwanted(FileState file)
		{
			if (!file.HasWaiters)
			{
				file.HasPolicy = false;
				file.HasPriority = false;
			}
		}

		/// <summary>Unity に渡した後なら、終わるまで片付けない。</summary>
		void Abandon(AssetJob job)
		{
			if (job.Operation != null)
			{
				return;
			}
			Log.Trace("abandon {0}", job.Entry.Key);
			if (job.Queued)
			{
				m_ReadStage.RemovePending(job);
				job.Queued = false;
			}
			foreach (var bundle in job.Bundles)
			{
				bundle.Waiting.Remove(job);
			}
			m_Jobs.Remove((job.Entry, job.Type ?? typeof(SceneOwner)));
			ReturnJob(job);
		}

		void OnLeaseReleasedByOwner(Lease lease)
		{
			if (lease.Pending != null)
			{
				Cancel(lease.Pending, new OperationCanceledException("The owner was destroyed: " + lease.Key));
				return;
			}
			ReleaseBundles(lease);
		}

		/// <summary>保持はプールへ戻す。</summary>
		void ReleaseBundles(Lease lease)
		{
			if (lease.Released)
			{
				return;
			}
			lease.Released = true;
			Log.Trace("release {0} by {1}", lease.Key, lease.Owner);
			var now = Time.realtimeSinceStartupAsDouble;
			foreach (var bundle in lease.Bundles)
			{
				bundle.RefCount--;
				Log.Trace("ref- {0} = {1} ({2})", bundle.Label, bundle.RefCount, lease.Key);
				if (bundle.RefCount == 0 && bundle.Status == BundleStatus.Open)
				{
					EnterCloseWait(bundle, now);
				}
			}
			if (lease.PlainPath != null)
			{
				ReleasePlain(lease.PlainPath);
			}
			if (lease.HeldFile != null)
			{
				if (m_HeldFiles.TryGetValue(lease.HeldFile, out var users) && users > 1)
				{
					m_HeldFiles[lease.HeldFile] = users - 1;
				}
				else
				{
					m_HeldFiles.Remove(lease.HeldFile);
				}
			}
			ReturnLease(lease);
		}

		/// <summary>列は手放した時刻の順になり、同じ時刻なら主バンドルが依存より前に並ぶ。</summary>
		void EnterCloseWait(BundleState bundle, double now)
		{
			if (bundle.InCloseWait)
			{
				return;
			}
			Log.Trace("close wait {0}", bundle.Label);
			bundle.ReleasedAt = now;
			bundle.InCloseWait = true;
			bundle.CloseWaitNext = null;
			bundle.CloseWaitPrev = m_CloseWaitLast;
			if (m_CloseWaitLast != null)
			{
				m_CloseWaitLast.CloseWaitNext = bundle;
			}
			else
			{
				m_CloseWaitFirst = bundle;
			}
			m_CloseWaitLast = bundle;
		}

		void RemoveCloseWait(BundleState bundle)
		{
			if (!bundle.InCloseWait)
			{
				return;
			}
			Log.Trace("leave close wait {0}", bundle.Label);
			if (bundle.CloseWaitPrev != null)
			{
				bundle.CloseWaitPrev.CloseWaitNext = bundle.CloseWaitNext;
			}
			else
			{
				m_CloseWaitFirst = bundle.CloseWaitNext;
			}
			if (bundle.CloseWaitNext != null)
			{
				bundle.CloseWaitNext.CloseWaitPrev = bundle.CloseWaitPrev;
			}
			else
			{
				m_CloseWaitLast = bundle.CloseWaitPrev;
			}
			bundle.CloseWaitPrev = null;
			bundle.CloseWaitNext = null;
			bundle.InCloseWait = false;
			bundle.ReleasedAt = -1;
		}

		public void ReleaseLease(Lease lease)
		{
			if (lease.Pending != null)
			{
				Cancel(lease.Pending, new OperationCanceledException("Released: " + lease.Key));
				return;
			}
			m_Owners.Remove(lease);
			ReleaseBundles(lease);
		}

		public void ReleaseOwner(object owner)
		{
			m_Owners.ReleaseOwner(owner);
		}

		public void ReleaseAll()
		{
			var owners = new List<object>();
			m_Owners.CollectOwners(owners);
			foreach (var owner in owners)
			{
				m_Owners.ReleaseOwner(owner);
			}
		}

		public SceneOwner RegisterScene(Scene scene)
		{
			var owner = new SceneOwner { Scene = scene };
			m_SceneOwners[scene] = owner;
			return owner;
		}

		void OnSceneUnloaded(Scene scene)
		{
			if (m_SceneOwners.Remove(scene, out var owner))
			{
				Log.Debug("scene unloaded, release its loads: {0}", scene.name);
				m_Owners.ReleaseOwner(owner);
			}
		}

		bool StartOpen(BundleState bundle)
		{
			bundle.Queued = false;
			if (bundle.Status != BundleStatus.Local && !(WebMode && bundle.Status == BundleStatus.Missing))
			{
				return false;
			}
			if (bundle.Waiting.Count == 0 && bundle.RefCount == 0)
			{
				// 待っていた読み込みが全部終わった。WebMode の再試行も、次に求められたら初めから数える
				bundle.Attempts = 0;
				bundle.Rounds = 0;
				return false;
			}
			try
			{
				BeginOpen(bundle);
			}
			catch (Exception exception)
			{
				bundle.Stream?.Dispose();
				bundle.Stream = null;
				if (exception is IOException || exception is InvalidDataException)
				{
					FailOpen(bundle, exception.Message);
				}
				else
				{
					// 復号の口が無い、鍵が不正などの設定の誤り。ファイルを消して取り直しても直らないので、そのまま失敗にする
					var error = new AssetBundleLoadException(bundle.Info.Name, "Cannot open the bundle (" + exception.Message + ")");
					RaiseError(AssetchelErrorKind.OpenBundle, bundle.Info.Name, error);
					FailBundle(bundle, error);
				}
				return false;
			}
			bundle.Status = BundleStatus.Opening;
			Log.Debug("open {0} (encrypted {1}, crc {2})", bundle.Label, bundle.Info.Encrypted, bundle.VerifyingCrc);
			return true;
		}

		void BeginOpen(BundleState bundle)
		{
			// 一度照合に通ったファイルは、名前に中身のハッシュを含むので、次からは照合しない
			var crc = NeedsCrc(bundle) ? bundle.Info.Crc : 0u;
			bundle.VerifyingCrc = crc != 0;
			if (WebMode)
			{
				if (bundle.Info.Encrypted)
				{
					throw new NotSupportedException("Encrypted bundles cannot be opened in WebMode");
				}
				var fileName = bundle.FileName;
				bundle.DownloadUrl = RemoteFor(bundle.Package) + "/" + fileName;
				var request = UnityWebRequestAssetBundle.GetAssetBundle(bundle.DownloadUrl, crc);
				try
				{
					m_Setup.Prepare(request, RequestInfo(bundle, fileName));
				}
				catch
				{
					request.Dispose();
					throw;
				}
				request.SendWebRequest();
				bundle.WebOpenRequest = request;
				bundle.LastProgressAt = Time.realtimeSinceStartupAsDouble;
				bundle.LastProgressBytes = 0;
				var delay = InjectedDelay(bundle.DownloadUrl);
				bundle.FaultReadyAt = delay > 0 ? Time.realtimeSinceStartupAsDouble + delay : 0;
				return;
			}
			var path = LocalPath(bundle);
			if (bundle.Info.Encrypted && BuiltinUrl.IsUrl(path))
			{
				// APK の中はファイルとして開けないので、メモリに読んでから復号して開く（IsOpenDone で続ける）
				RequireCrypto(bundle.Package);
				var read = UnityWebRequest.Get(path);
				read.SendWebRequest();
				bundle.BuiltinRead = read;
				return;
			}
			AssetBundleCreateRequest open;
			if (bundle.Info.Encrypted)
			{
				var crypto = RequireCrypto(bundle.Package);
				bundle.Stream = AssetLoader.OpenDecrypting(File.OpenRead(path), crypto);
				open = AssetBundle.LoadFromStreamAsync(bundle.Stream, crc);
			}
			else
			{
				open = AssetBundle.LoadFromFileAsync(path, crc);
			}
			// Unity の優先度は 0 未満を受け付けないので、低い優先度は 0 にそろえる
			open.priority = Math.Max(0, bundle.Priority);
			bundle.OpenRequest = open;
		}

		/// <summary>メモリに読んでいたものは、読み終わったところで開き始める。</summary>
		bool IsOpenDone(BundleState bundle)
		{
			if (bundle.BuiltinRead != null)
			{
				if (!bundle.BuiltinRead.isDone)
				{
					return false;
				}
				OpenFromMemory(bundle);
			}
			return bundle.OpenDone && (bundle.WebOpenRequest == null || Time.realtimeSinceStartupAsDouble >= bundle.FaultReadyAt);
		}

		void OpenFromMemory(BundleState bundle)
		{
			var read = bundle.BuiltinRead;
			bundle.BuiltinRead = null;
			try
			{
				if (read.result != UnityWebRequest.Result.Success)
				{
					throw new IOException($"Cannot read the built-in bundle ({read.error}): {read.url}");
				}
				bundle.Stream = RequireCrypto(bundle.Package).OpenRead(new MemoryStream(read.downloadHandler.data, false));
				var open = AssetBundle.LoadFromStreamAsync(bundle.Stream, bundle.VerifyingCrc ? bundle.Info.Crc : 0u);
				open.priority = Math.Max(0, bundle.Priority);
				bundle.OpenRequest = open;
			}
			finally
			{
				read.Dispose();
			}
		}

		void OnOpened(BundleState bundle)
		{
			AssetBundle assetBundle;
			if (bundle.WebOpenRequest != null)
			{
				var request = bundle.WebOpenRequest;
				bundle.WebOpenRequest = null;
				var injected = InjectFailure(bundle.DownloadUrl, out var forced);
				assetBundle = !injected && request.result == UnityWebRequest.Result.Success ? DownloadHandlerAssetBundle.GetContent(request) : null;
				if (assetBundle == null)
				{
					// 取得の失敗と同じく、再試行・問い合わせ・未接続の待ちに回す
					var webError = injected ? "failed by fault injection" : request.error ?? "cannot open the bundle from the url";
					var code = injected ? forced : request.responseCode;
					var result = injected ? UnityWebRequest.Result.ProtocolError : request.result;
					var retryAfter = injected ? null : request.GetResponseHeader("Retry-After");
					request.Dispose();
					RetryOrFail(bundle, webError, code, retryAfter, true, result);
					return;
				}
				request.Dispose();
				bundle.Attempts = 0;
				bundle.Rounds = 0;
			}
			else
			{
				assetBundle = bundle.OpenRequest.assetBundle;
				bundle.OpenRequest = null;
			}
			if (assetBundle == null)
			{
				bundle.Stream?.Dispose();
				bundle.Stream = null;
				bundle.Status = WebMode ? BundleStatus.Missing : BundleStatus.Local;
				FailOpen(bundle, OpenFailureReason(bundle));
				return;
			}
			if (bundle.VerifyingCrc)
			{
				MarkVerified(bundle);
				bundle.VerifyingCrc = false;
			}
			BundlesOpened++;
			bundle.Bundle = assetBundle;
			bundle.Status = BundleStatus.Open;
			Log.Debug("opened {0}, waiting loads {1}", bundle.Label, bundle.Waiting.Count);
			// 回している間に足されないよう、一覧ごと入れ替える
			var waiting = bundle.Waiting;
			bundle.Waiting = m_ScratchJobs;
			m_ScratchJobs = waiting;
			foreach (var job in waiting)
			{
				job.PendingBundles--;
				if (job.PendingBundles == 0)
				{
					EnqueueRead(job);
				}
			}
			waiting.Clear();
			if (bundle.RefCount == 0)
			{
				EnterCloseWait(bundle, Time.realtimeSinceStartupAsDouble);
			}
		}

		string OpenFailureReason(BundleState bundle)
		{
			var path = LocalPath(bundle);
			if (!BuiltinUrl.IsUrl(path) && !File.Exists(path))
			{
				return "file not found: " + path;
			}
			return bundle.VerifyingCrc ? "CRC mismatch, corrupted or cannot be decrypted" : "corrupted or cannot be decrypted";
		}

		void FailOpen(BundleState bundle, string reason)
		{
			var handling = bundle.HasPolicy ? bundle.Policy.OpenHandling : Tuning.OpenErrors;
			var exception = new AssetBundleLoadException(bundle.Info.Name, "Cannot open the bundle (" + reason + ")");
			var retry = handling == AssetErrorHandling.Redownload && !bundle.Redownloaded && !bundle.Builtin && !WebMode
				&& RemoteFor(bundle.Package) != null;
			RaiseError(AssetchelErrorKind.OpenBundle, bundle.Info.Name, exception, willRetry: retry);
			bundle.VerifyingCrc = false;
			if (retry)
			{
				Log.Debug("discard and download again {0}", bundle.Label);
				bundle.Redownloaded = true;
				if (!TryDiscardLocal(bundle, out var deleteError))
				{
					FailBundle(bundle, new AssetBundleLoadException(bundle.Info.Name, "Cannot delete the broken file: " + deleteError.Message));
					return;
				}
				EnqueueDownload(bundle);
				return;
			}
			FailBundle(bundle, exception);
		}

		bool StartRead(AssetJob job)
		{
			job.Queued = false;
			if (job.Requests.Count == 0)
			{
				return false;
			}
			var main = job.Bundles[0];
			var operation = main.Bundle.LoadAssetAsync(job.Entry.AssetName, job.Type);
			operation.priority = Math.Max(0, job.Priority);
			job.Operation = operation;
			// 読んでいる間は依存も閉じない。要求が全部取り消されても Unity の読み込みは続き、依存の中身を参照する
			foreach (var bundle in job.Bundles)
			{
				bundle.ActiveReads++;
			}
			Log.Debug("read {0} ({1}) from {2}", job.Entry.Key, job.Type, main.Label);
			return true;
		}

		void OnRead(AssetJob job)
		{
			var main = job.Bundles[0];
			foreach (var bundle in job.Bundles)
			{
				bundle.ActiveReads--;
			}
			var asset = job.Operation.asset;
			job.Operation = null;
			AssetsRead++;

			Exception error = null;
			if (asset == null)
			{
				error = new InvalidOperationException($"Asset is not in the bundle ({job.Type.Name}): {job.Entry.AssetName}");
				RaiseError(AssetchelErrorKind.LoadAsset, job.Entry.Key, error);
			}
			else
			{
				AddCached(main, (job.Entry, job.Type), asset);
			}
			CompleteJob(job, asset, error);
		}

		void CompleteJob(AssetJob job, Object asset, Exception error)
		{
			Log.Debug("complete {0} ({1}), requests {2}", job.Entry.Key, (object)job.Type ?? "scene", job.Requests.Count);
			m_Jobs.Remove((job.Entry, job.Type ?? typeof(SceneOwner)));
			foreach (var request in job.Requests)
			{
				var lease = request.Lease;
				lease.Pending = null;
				if (error == null && request.Accepts(asset))
				{
					m_Deliveries.Add(new Delivery { Request = request, Asset = asset });
					continue;
				}
				m_Owners.Remove(lease);
				ReleaseBundles(lease);
				var failure = error;
				if (failure == null)
				{
					failure = new InvalidCastException($"Type mismatch: {job.Entry.Key} is {asset?.GetType().Name}");
					RaiseError(AssetchelErrorKind.LoadAsset, job.Entry.Key, failure);
				}
				m_Deliveries.Add(new Delivery { Request = request, Error = failure });
			}
			ReturnJob(job);
		}

		void FailBundle(BundleState bundle, Exception error)
		{
			Log.Debug("fail {0}, waiting loads {1}: {2}", bundle.Label, bundle.Waiting.Count, error.Message);
			var waiting = bundle.Waiting;
			bundle.Waiting = m_ScratchJobs;
			m_ScratchJobs = waiting;
			foreach (var job in waiting)
			{
				m_Jobs.Remove((job.Entry, job.Type ?? typeof(SceneOwner)));
				foreach (var other in job.Bundles)
				{
					if (other != bundle)
					{
						other.Waiting.Remove(job);
					}
				}
				if (job.Queued)
				{
					m_ReadStage.RemovePending(job);
					job.Queued = false;
				}
				foreach (var request in job.Requests)
				{
					var lease = request.Lease;
					lease.Pending = null;
					m_Owners.Remove(lease);
					ReleaseBundles(lease);
					m_Deliveries.Add(new Delivery { Request = request, Error = error });
				}
				foreach (var other in job.Bundles)
				{
					ForgetPolicyIfUnwanted(other);
				}
				ReturnJob(job);
			}
			waiting.Clear();
			NotifyLocalWaiters(bundle, error);
			ForgetPolicyIfUnwanted(bundle);
		}

		bool StartClose(BundleState bundle)
		{
			bundle.Queued = false;
			if (bundle.Status != BundleStatus.Open || bundle.RefCount > 0 || bundle.ActiveReads > 0)
			{
				return false;
			}
			DropCached(bundle);
			bundle.CloseRequest = bundle.Bundle.UnloadAsync(!bundle.KeepObjects);
			bundle.Status = BundleStatus.Closing;
			Log.Debug("close {0} (unload objects {1})", bundle.Label, !bundle.KeepObjects);
			return true;
		}

		void OnClosed(BundleState bundle)
		{
			bundle.CloseRequest = null;
			FinishClose(bundle);
		}

		void FinishClose(BundleState bundle)
		{
			bundle.Bundle = null;
			bundle.Stream?.Dispose();
			bundle.Stream = null;
			bundle.KeepObjects = false;
			bundle.Priority = 0;
			bundle.HasPriority = false;
			bundle.HasPolicy = false;
			bundle.Status = WebMode ? BundleStatus.Missing : BundleStatus.Local;
			Log.Debug("closed {0}", bundle.Label);
			if (bundle.Waiting.Count > 0)
			{
				EnqueueOpen(bundle);
			}
		}

		void OnDownloadError(FileState file, Exception error)
		{
			file.Queued = false;
			if (file.Download != null)
			{
				file.Download.Abort();
				file.Download.Dispose();
				file.Download = null;
			}
			file.AbortedByCancel = false;
			file.Status = IsLocalStatus(file) ? file.Status : BundleStatus.Missing;
			RaiseError(AssetchelErrorKind.Download, file.Label, error, file.DownloadUrl, file.Attempts + 1);
			file.Attempts = 0;
			file.Rounds = 0;
			FailFile(file, error);
		}

		void OnOpenError(BundleState bundle, Exception error)
		{
			bundle.Queued = false;
			bundle.VerifyingCrc = false;
			if (bundle.Status == BundleStatus.Opening)
			{
				// 開く途中だったものは、開けても使わずに閉じる
				var opened = bundle.OpenRequest?.assetBundle;
				if (opened != null)
				{
					opened.Unload(true);
				}
				bundle.OpenRequest = null;
				bundle.WebOpenRequest?.Abort();
				bundle.WebOpenRequest?.Dispose();
				bundle.WebOpenRequest = null;
				bundle.BuiltinRead?.Abort();
				bundle.BuiltinRead?.Dispose();
				bundle.BuiltinRead = null;
				bundle.Stream?.Dispose();
				bundle.Stream = null;
				bundle.Status = WebMode ? BundleStatus.Missing : BundleStatus.Local;
			}
			RaiseError(AssetchelErrorKind.OpenBundle, bundle.Info.Name, error);
			FailBundle(bundle, error);
		}

		void OnReadError(AssetJob job, Exception error)
		{
			job.Queued = false;
			if (job.Operation != null)
			{
				foreach (var bundle in job.Bundles)
				{
					bundle.ActiveReads--;
				}
				job.Operation = null;
			}
			RaiseError(AssetchelErrorKind.LoadAsset, job.Entry.Key, error);
			// 完了の処理の途中で投げたなら、もう表から外れている
			if (m_Jobs.TryGetValue((job.Entry, job.Type ?? typeof(SceneOwner)), out var registered) && registered == job)
			{
				CompleteJob(job, null, error);
			}
		}

		void OnCloseError(BundleState bundle, Exception error)
		{
			bundle.Queued = false;
			RaiseError(AssetchelErrorKind.OpenBundle, bundle.Info.Name, error);
			if (bundle.Status != BundleStatus.Open && bundle.Status != BundleStatus.Closing)
			{
				return;
			}
			if (bundle.CloseRequest == null && bundle.Bundle != null)
			{
				try
				{
					bundle.Bundle.Unload(!bundle.KeepObjects);
				}
				catch (Exception unloadError)
				{
					Log.Error("{0}", unloadError);
				}
			}
			bundle.CloseRequest = null;
			try
			{
				DropCached(bundle);
			}
			catch (Exception dropError)
			{
				Log.Error("{0}", dropError);
				bundle.Cached.Clear();
			}
			FinishClose(bundle);
		}

		/// <summary>Play モード中は、シーン上の隠しコンポーネントにも参照を持たせる。</summary>
		void AddCached(BundleState main, (EntryInfo, Type) key, Object asset)
		{
			if (m_Cache.TryGetValue(key, out var previous))
			{
				ReleaseSlot(previous.Slot);
			}
			var slot = -1;
			if (Application.isPlaying)
			{
				if (m_Anchor == null)
				{
					CreateAnchor();
				}
				slot = m_Anchor.Assets.Count;
				m_Anchor.Assets.Add(asset);
				m_AnchorKeys.Add(key);
			}
			m_Cache[key] = new CachedAsset { Asset = asset, Slot = slot };
			main.Cached.Add(key);
			Log.Trace("cache add {0} ({1}) in {2}", key.Item1.Key, key.Item2, main.Label);
		}

		void RekeyCachedAsset((EntryInfo, Type) from, (EntryInfo, Type) to)
		{
			if (!m_Cache.Remove(from, out var cached))
			{
				return;
			}
			m_Cache[to] = cached;
			if (cached.Slot >= 0 && cached.Slot < m_AnchorKeys.Count)
			{
				m_AnchorKeys[cached.Slot] = to;
			}
		}

		void RemoveCached((EntryInfo, Type) key)
		{
			if (m_Cache.Remove(key, out var cached))
			{
				Log.Trace("cache remove {0} ({1})", key.Item1.Key, key.Item2);
				ReleaseSlot(cached.Slot);
			}
		}

		/// <summary>利用側に破棄されていたら、読み込み済みの表に残っている分の参照を張り直す。</summary>
		void CreateAnchor()
		{
			m_Anchor = RuntimeAssetchel.Create(this);
			foreach (var key in m_AnchorKeys)
			{
				m_Anchor.Assets.Add(m_Cache.TryGetValue(key, out var cached) ? cached.Asset : null);
			}
		}

		/// <summary>隠しコンポーネントが破棄されていても位置の表は詰める。作り直すときに、この表から張り直す。</summary>
		void ReleaseSlot(int slot)
		{
			if (slot < 0 || slot >= m_AnchorKeys.Count)
			{
				return;
			}
			var hasAnchor = m_Anchor != null;
			var last = m_AnchorKeys.Count - 1;
			if (slot != last)
			{
				var moved = m_AnchorKeys[last];
				m_AnchorKeys[slot] = moved;
				if (hasAnchor)
				{
					m_Anchor.Assets[slot] = m_Anchor.Assets[last];
				}
				if (m_Cache.TryGetValue(moved, out var cached))
				{
					cached.Slot = slot;
					m_Cache[moved] = cached;
				}
			}
			m_AnchorKeys.RemoveAt(last);
			if (hasAnchor)
			{
				m_Anchor.Assets.RemoveAt(last);
			}
		}

		void DropCached(BundleState bundle)
		{
			foreach (var key in bundle.Cached)
			{
				RemoveCached(key);
			}
			bundle.Cached.Clear();
		}

		/// <summary>列は時刻の順なので、猶予が過ぎていないものに当たったら止める。</summary>
		void PromoteCloseWait()
		{
			var delay = Tuning.UnloadDelaySeconds;
			if (delay < 0 || m_CloseWaitFirst == null)
			{
				return;
			}
			var now = Time.realtimeSinceStartupAsDouble;
			var bundle = m_CloseWaitFirst;
			while (bundle != null)
			{
				var next = bundle.CloseWaitNext;
				if (bundle.RefCount > 0 || bundle.Status != BundleStatus.Open)
				{
					RemoveCloseWait(bundle);
				}
				else if (now - bundle.ReleasedAt < delay)
				{
					break;
				}
				else if (bundle.ActiveReads == 0)
				{
					RemoveCloseWait(bundle);
					bundle.Queued = true;
					m_CloseStage.Enqueue(bundle);
					Log.Trace("queue close {0}", bundle.Label);
				}
				bundle = next;
			}
		}

		public void UnloadUnused(Func<BundleState, bool> filter = null)
		{
			for (var running = m_CloseStage.FirstRunning; running != null; running = Stage<BundleState>.Next(running))
			{
				running.CloseRequest?.WaitForCompletion();
			}
			m_CloseStage.Collect(m_IsCloseDone, m_OnClosed);

			var targets = new List<BundleState>();
			while (m_CloseWaitFirst != null)
			{
				var waiting = m_CloseWaitFirst;
				RemoveCloseWait(waiting);
				targets.Add(waiting);
			}
			m_CloseStage.DrainPending(targets);
			Log.Debug("unload unused, candidates {0}", targets.Count);
			var now = Time.realtimeSinceStartupAsDouble;
			foreach (var bundle in targets)
			{
				bundle.Queued = false;
				var closable = bundle.Status == BundleStatus.Open && bundle.RefCount == 0 && bundle.ActiveReads == 0;
				if (!closable || filter != null && !filter(bundle))
				{
					if (bundle.RefCount == 0 && bundle.Status == BundleStatus.Open)
					{
						EnterCloseWait(bundle, now);
					}
					continue;
				}
				DropCached(bundle);
				bundle.Bundle.UnloadAsync(!bundle.KeepObjects).WaitForCompletion();
				FinishClose(bundle);
			}
		}

		public void Tick()
		{
			if (m_Stopped)
			{
				return;
			}
			m_Owners.Sweep();
			ProcessCancelled();
			// 問い合わせの口とリトライの口は利用側の処理なので、その中で止められることがある
			ProcessAnswers();
			if (m_Stopped)
			{
				return;
			}
			PromoteCloseWait();
			PromoteRetries();
			CheckTimeouts();
			CheckLocalWaits();

			var tuning = Tuning;
			m_DownloadStage.Collect(m_IsDownloadDone, m_OnDownloaded);
			if (m_Stopped)
			{
				return;
			}
			m_OpenStage.Collect(m_IsOpenDone, m_OnOpened);
			m_ReadStage.Collect(m_IsReadDone, m_OnRead);
			m_CloseStage.Collect(m_IsCloseDone, m_OnClosed);

			// 0 以下では何も始まらず、読み込みが終わらないまま止まるので、少なくとも 1 つは進める。閉じる段は 0 で止めてよい
			m_DownloadStage.Start(Math.Max(1, tuning.DownloadConcurrency), m_StartDownload, 0, m_CanStartDownload);
			m_OpenStage.Start(Math.Max(1, tuning.OpenConcurrency), m_StartOpen);
			m_ReadStage.Start(Math.Max(1, tuning.ReadConcurrency), m_StartRead);
			m_CloseStage.Start(tuning.UnloadConcurrency, m_StartClose, tuning.UnloadBudgetMs);

			Deliver(tuning.DeliveryBudgetMs);
		}

		void ProcessCancelled()
		{
			if (m_Cancelled.Count == 0)
			{
				return;
			}
			List<CancelTicket> cancelled;
			lock (m_CancelGate)
			{
				cancelled = m_Cancelled;
				m_Cancelled = m_CancelledBack;
				m_CancelledBack = cancelled;
			}
			try
			{
				foreach (var ticket in cancelled)
				{
					var request = ticket.Request;
					if (request == null || request.Generation != ticket.Generation)
					{
						continue;
					}
					// ここでプールへ戻すので、要求を渡すときに RecycleTicket がもう一度戻さないよう外しておく
					if (request.Ticket == ticket)
					{
						request.Ticket = null;
					}
					Cancel(request, new OperationCanceledException("Cancelled: " + request.Lease?.Key));
				}
			}
			finally
			{
				lock (m_CancelGate)
				{
					foreach (var ticket in cancelled)
					{
						ticket.Request = null;
						ticket.Queued = false;
						m_TicketPool.Push(ticket);
					}
				}
				cancelled.Clear();
			}
		}

		/// <summary>続きの中で止める処理が呼ばれると、ここに入れ子で入る。詰めるのは一番外側だけにする。</summary>
		void Deliver(float budgetMs)
		{
			if (m_DeliveryHead >= m_Deliveries.Count)
			{
				return;
			}
			var begin = Stopwatch.GetTimestamp();
			var delivered = 0;
			m_DeliverDepth++;
			try
			{
				// 継続の中で新しい完了が足されることがあるので、毎回数え直す
				while (m_DeliveryHead < m_Deliveries.Count)
				{
					if (budgetMs > 0 && delivered > 0
						&& (Stopwatch.GetTimestamp() - begin) * 1000.0 / Stopwatch.Frequency >= budgetMs)
					{
						break;
					}
					var delivery = m_Deliveries[m_DeliveryHead];
					m_Deliveries[m_DeliveryHead] = default;
					m_DeliveryHead++;
					delivered++;
					try
					{
						if (delivery.Callback != null)
						{
							delivery.Callback(delivery.Error);
							continue;
						}
						delivery.Request.Cancellation.Dispose();
						RecycleTicket(delivery.Request);
						if (delivery.Error == null)
						{
							delivery.Request.Deliver(delivery.Asset);
						}
						else
						{
							delivery.Request.Fail(delivery.Error);
						}
					}
					catch (Exception exception)
					{
						Log.Error("{0}", exception);
					}
				}
			}
			finally
			{
				m_DeliverDepth--;
				if (m_DeliverDepth == 0)
				{
					m_Deliveries.RemoveRange(0, m_DeliveryHead);
					m_DeliveryHead = 0;
				}
			}
		}

		public ShutdownResult Shutdown()
		{
			Log.Info("shutdown");
			var result = new ShutdownResult { Leftovers = CancelEverything() };
			foreach (var file in AllFiles())
			{
				if (file is BundleState bundle)
				{
					// 結果を引くとその場で終わる。取り消しを渡すのは閉じ終えた後
					bundle.OpenRequest?.assetBundle?.Unload(true);
					bundle.OpenRequest = null;
					bundle.CloseRequest?.WaitForCompletion();
					bundle.CloseRequest = null;
				}
			}
			foreach (var operation in m_PendingReads)
			{
				_ = operation.asset;
			}
			m_PendingReads.Clear();
			foreach (var file in AllFiles())
			{
				if (file is BundleState bundle)
				{
					if (bundle.Bundle != null)
					{
						bundle.Bundle.Unload(true);
					}
					bundle.Bundle = null;
					bundle.Stream?.Dispose();
					bundle.Stream = null;
				}
			}
			FinishShutdown();
			return result;
		}

		/// <summary>閉じ終わるのは待たず、<see cref="ShutdownResult.Unloading"/> で返す。</summary>
		public async ValueTask<ShutdownResult> ShutdownAsync()
		{
			Log.Info("shutdown (async)");
			var result = new ShutdownResult { Leftovers = CancelEverything() };
			// 閉じ終わるまでフレームを待つので、取り消しは先に渡す。呼んだ側が終了を記録済みなので、
			// 続きから初期化しても、この終了を待ってから始まる
			Deliver(0);
			while (HasNativeWork())
			{
				await Awaitable.NextFrameAsync();
			}
			m_PendingReads.Clear();
			foreach (var file in AllFiles())
			{
				if (file is not BundleState bundle)
				{
					continue;
				}
				var opened = bundle.OpenRequest?.assetBundle;
				bundle.OpenRequest = null;
				bundle.CloseRequest = null;
				var target = bundle.Bundle != null ? bundle.Bundle : opened;
				if (target != null)
				{
					result.Unloading.Add((target.UnloadAsync(true), bundle.Stream));
				}
				else
				{
					bundle.Stream?.Dispose();
				}
				bundle.Bundle = null;
				bundle.Stream = null;
			}
			FinishShutdown();
			return result;
		}

		bool HasNativeWork()
		{
			foreach (var operation in m_PendingReads)
			{
				if (!operation.isDone)
				{
					return true;
				}
			}
			foreach (var file in AllFiles())
			{
				if (file is BundleState bundle
					&& (bundle.OpenRequest != null && !bundle.OpenRequest.isDone || bundle.CloseRequest != null && !bundle.CloseRequest.isDone))
				{
					return true;
				}
			}
			return false;
		}

		/// <summary>止めるときに、Unity の読み込みの処理を待つための一覧。</summary>
		readonly List<AssetBundleRequest> m_PendingReads = new List<AssetBundleRequest>();

		/// <summary>
		/// 取り消しは渡す一覧に積むだけで、ここでは利用側の続きを呼ばない。
		/// 手放されないまま残っていた読み込みがあれば、その説明を返す。
		/// </summary>
		string CancelEverything()
		{
			m_Stopped = true;
			SceneManager.sceneUnloaded -= OnSceneUnloaded;
			string leftovers = null;
			if (m_Owners.LeaseCount > 0)
			{
				var text = new StringBuilder();
				m_Owners.Describe(text);
				leftovers = text.ToString();
			}
			for (var i = m_DeliveryHead; i < m_Deliveries.Count; i++)
			{
				var delivery = m_Deliveries[i];
				if (delivery.Error == null)
				{
					delivery.Asset = null;
					delivery.Error = new OperationCanceledException("Assetchel was shut down");
					m_Deliveries[i] = delivery;
				}
			}
			foreach (var job in new List<AssetJob>(m_Jobs.Values))
			{
				if (job.Operation != null)
				{
					m_PendingReads.Add(job.Operation);
				}
				foreach (var request in job.Requests)
				{
					m_Deliveries.Add(new Delivery { Request = request, Error = new OperationCanceledException("Assetchel was shut down") });
				}
				job.Requests.Clear();
			}
			m_Jobs.Clear();
			m_LocalWaits.Clear();
			foreach (var file in AllFiles())
			{
				file.Download?.Abort();
				file.Download?.Dispose();
				file.Download = null;
				foreach (var waiter in file.LocalWaiters)
				{
					m_Deliveries.Add(new Delivery { Callback = waiter, Error = new OperationCanceledException("Assetchel was shut down") });
				}
				file.LocalWaiters.Clear();
				if (file is BundleState bundle)
				{
					bundle.WebOpenRequest?.Abort();
					bundle.WebOpenRequest?.Dispose();
					bundle.WebOpenRequest = null;
					bundle.BuiltinRead?.Abort();
					bundle.BuiltinRead?.Dispose();
					bundle.BuiltinRead = null;
				}
			}
			return leftovers;
		}

		void FinishShutdown()
		{
			m_DownloadStage.Clear();
			m_OpenStage.Clear();
			m_ReadStage.Clear();
			m_CloseStage.Clear();
			while (m_CloseWaitFirst != null)
			{
				RemoveCloseWait(m_CloseWaitFirst);
			}
			m_RetryWait.Clear();
			m_Cache.Clear();
			m_AnchorKeys.Clear();
			if (m_Anchor != null)
			{
				if (Application.isPlaying)
				{
					Object.Destroy(m_Anchor.gameObject);
				}
				else
				{
					Object.DestroyImmediate(m_Anchor.gameObject);
				}
				m_Anchor = null;
			}
			m_Owners.Clear();
			m_SceneOwners.Clear();
			Deliver(0);
#if UNITY_EDITOR
			// Play モード外で開いたものは数えていないので、ここでまとめて手放す
			EditorBundleCache.Release(this);
#endif
		}

		public IEnumerable<FileState> AllFiles()
		{
			foreach (var bundle in m_Bundles)
			{
				if (bundle != null)
				{
					yield return bundle;
				}
			}
			foreach (var raw in m_Raws.Values)
			{
				yield return raw;
			}
		}
	}

	internal sealed class ShutdownResult
	{
		/// <summary>手放されないまま残っていた読み込みの説明。無ければ null。</summary>
		public string Leftovers;

		/// <summary><see cref="AssetchelRuntime.ShutdownAsync"/> だけが積む。次の初期化が、閉じ終わるのを待つ。</summary>
		public readonly List<(AssetBundleUnloadOperation Operation, Stream Stream)> Unloading =
			new List<(AssetBundleUnloadOperation, Stream)>();
	}
}