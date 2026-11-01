using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Assetchel.Logger;
using UnityEngine;
using UnityEngine.Networking;

namespace Assetchel
{
	internal sealed partial class AssetchelRuntime
	{
		sealed class PackageRoot
		{
			public string LocalRoot;
			public string RemoteBaseUrl;
			public HashSet<string> LocalFiles;
			public IAssetchelCrypto Crypto;
		}

		readonly HashSet<string> m_CachedFiles;
		readonly Dictionary<string, PackageRoot> m_PackageRoots = new Dictionary<string, PackageRoot>(StringComparer.Ordinal);
		readonly List<FileState> m_RetryWait = new List<FileState>();
		List<(FileState File, AssetchelRetryRequest Request, bool Retry)> m_Answers = new List<(FileState, AssetchelRetryRequest, bool)>();
		List<(FileState File, AssetchelRetryRequest Request, bool Retry)> m_AnswersBack = new List<(FileState, AssetchelRetryRequest, bool)>();

		/// <summary>全体の口（<see cref="RetryHandler"/>）で問い合わせる分。一括ダウンロードの分は、それぞれが持つ。</summary>
		readonly RetryPrompt m_RetryPrompt = new RetryPrompt();

		readonly object m_AnswerGate = new object();
		readonly System.Random m_Random = new System.Random();

		string RemoteFor(string package)
		{
			if (package != null && m_PackageRoots.TryGetValue(package, out var root) && root.RemoteBaseUrl != null)
			{
				return root.RemoteBaseUrl;
			}
			return m_Setup.RemoteBaseUrl;
		}

		/// <summary>バンドルは Unity の CRC、生データは MD5 で照合する。</summary>
		bool NeedsCrc(FileState file)
		{
			return Tuning.VerifyCrc && !file.Builtin && !IsVerified(file);
		}

		bool IsVerified(FileState file)
		{
			if (file.VerifiedAt < 0)
			{
				return false;
			}
			var lifetime = Tuning.VerificationLifetimeSeconds;
			return lifetime < 0 || Time.realtimeSinceStartupAsDouble - file.VerifiedAt < lifetime;
		}

		/// <summary>初めて使う前に照合するか。</summary>
		public bool NeedsRawHashCheck(RawState raw) => !WebMode && NeedsCrc(raw);

		/// <exception cref="AssetBundleLoadException">消せなかった（ほかのプロセスが掴んでいるなど）。</exception>
		public void DiscardLocal(FileState file)
		{
			if (!TryDiscardLocal(file, out var error))
			{
				throw new AssetBundleLoadException(file.Label, "Cannot delete the broken file: " + error.Message);
			}
		}

		/// <summary>消せなければ false で、状態は変えない。</summary>
		bool TryDiscardLocal(FileState file, out Exception error)
		{
			error = null;
			var path = LocalPath(file);
			try
			{
				if (!file.Builtin && File.Exists(path))
				{
					File.Delete(path);
				}
			}
			catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
			{
				error = exception;
				RaiseError(AssetchelErrorKind.Storage, file.Label, exception, attempt: file.Attempts + 1);
				return false;
			}
			m_CachedFiles.Remove(file.FileName);
			file.Status = BundleStatus.Missing;
			file.VerifiedAt = -1;
			Log.Debug("discard local {0}", file.Label);
			return true;
		}

		/// <summary>
		/// 実行中だけ覚える。名前に中身のハッシュを含むので、有効時間の内は同じファイルを照合し直さない。
		/// </summary>
		public void MarkVerified(FileState file)
		{
			file.VerifiedAt = Time.realtimeSinceStartupAsDouble;
			Log.Trace("verified {0}", file.Label);
		}

		IAssetchelCrypto CryptoFor(string package)
		{
			if (package != null && m_PackageRoots.TryGetValue(package, out var root) && root.Crypto != null)
			{
				return root.Crypto;
			}
			return m_Setup.Crypto;
		}

		IAssetchelCrypto RequireCrypto(string package)
		{
			return CryptoFor(package)
				?? throw new InvalidOperationException($"No crypto for encrypted files in package '{package}'. Set AssetchelSetup.Crypto or AssetPackageSource.Crypto.");
		}

		static AssetchelRequestInfo RequestInfo(FileState file, string fileName)
		{
			if (file is BundleState bundle)
			{
				var key = bundle.Waiting.Count > 0 ? bundle.Waiting[0].Entry.Key : null;
				return new AssetchelRequestInfo(AssetchelRequestKind.Bundle, file.Package, fileName, bundle.Info.Name, key);
			}
			return new AssetchelRequestInfo(AssetchelRequestKind.Raw, file.Package, fileName, null, ((RawState)file).Info.Key);
		}

		string LocalPath(FileState file)
		{
			if (file.Builtin && m_PackageRoots.TryGetValue(file.Package, out var root))
			{
				return Path.Combine(root.LocalRoot, file.FileName);
			}
			return Path.Combine(m_Setup.CacheRoot ?? "", file.FileName);
		}

		BundleStatus InitialStatus(string package, string fileName, out bool builtin)
		{
			builtin = m_PackageRoots.TryGetValue(package, out var root) && root.LocalFiles.Contains(fileName);
			return builtin || m_CachedFiles.Contains(fileName) ? BundleStatus.Local : BundleStatus.Missing;
		}

		void EnqueueDownload(FileState file)
		{
			if (file.Queued || file.Status != BundleStatus.Missing || file.NextAttemptAt >= 0 || file.AwaitingAnswer)
			{
				return;
			}
			// WebMode では手元に置かず、開く段で URL から直接取る。再試行の予定や返事の待ちは、取得と同じに扱う
			if (WebMode && file is BundleState webBundle)
			{
				EnqueueOpen(webBundle);
				return;
			}
			file.Queued = true;
			m_DownloadStage.Enqueue(file);
			Log.Trace("queue download {0}", file.Label);
		}

		bool CanStartDownload(FileState file)
		{
			var tuning = Tuning;
			if (!tuning.DeferLowPriorityDownloads || file.Priority >= tuning.LowPriorityBelow)
			{
				return true;
			}
			var below = 0;
			for (var running = m_DownloadStage.FirstRunning; running != null; running = Stage<FileState>.Next(running))
			{
				if (running.Priority >= tuning.LowPriorityBelow)
				{
					return false;
				}
				below++;
			}
			return below < tuning.LowPriorityDownloadConcurrency;
		}

		bool StartDownload(FileState file)
		{
			file.Queued = false;
			if (file.Status != BundleStatus.Missing)
			{
				// 待っている間に手元に来た
				AfterLocal(file);
				return false;
			}
			if (!file.HasWaiters)
			{
				// 待っていた読み込みが全部終わった。再試行の予定が残っていても取らない。次に求められたら初めから数える
				file.Attempts = 0;
				file.Rounds = 0;
				return false;
			}
			var remote = file.CopyFrom ?? RemoteFor(file.Package);
			if (remote == null || string.IsNullOrEmpty(m_Setup.CacheRoot))
			{
				FailFile(file, new AssetBundleLoadException(file.Label, "No remote URL or cache root is set"));
				return false;
			}
			Directory.CreateDirectory(m_Setup.CacheRoot);
			// ファイル名は名前とハッシュから毎回作るので、1 回だけ作って使い回す
			var fileName = file.FileName;
			file.DownloadUrl = remote + "/" + fileName;
			file.DownloadPart = Path.Combine(m_Setup.CacheRoot, fileName + ".part");
			var request = UnityWebRequest.Get(file.DownloadUrl);
			request.downloadHandler = new DownloadHandlerFile(file.DownloadPart) { removeFileOnAbort = true };
			try
			{
				m_Setup.Prepare(request, RequestInfo(file, fileName));
			}
			catch
			{
				request.Dispose();
				throw;
			}
			request.SendWebRequest();
			file.Download = request;
			file.Status = BundleStatus.Downloading;
			Log.Debug("download {0} ({1} bytes): {2}", file.Label, file.Bytes, file.DownloadUrl);
			file.LastProgressAt = Time.realtimeSinceStartupAsDouble;
			file.LastProgressBytes = 0;
			var delay = InjectedDelay(file.DownloadUrl);
			file.FaultReadyAt = delay > 0 ? Time.realtimeSinceStartupAsDouble + delay : 0;
			return true;
		}

		bool IsDownloadDone(FileState file)
		{
			return file.Download.isDone && Time.realtimeSinceStartupAsDouble >= file.FaultReadyAt;
		}

		void CheckTimeouts()
		{
			var now = Time.realtimeSinceStartupAsDouble;
			for (var file = m_DownloadStage.FirstRunning; file != null; file = Stage<FileState>.Next(file))
			{
				var request = file.Download;
				if (request == null || request.isDone)
				{
					continue;
				}
				if (request.downloadedBytes != file.LastProgressBytes)
				{
					file.LastProgressBytes = request.downloadedBytes;
					file.LastProgressAt = now;
					continue;
				}
				var timeout = (file.HasPolicy ? file.Policy.Retry : Tuning.Retry).TimeoutSeconds;
				if (timeout > 0 && now - file.LastProgressAt > timeout)
				{
					Log.Debug("download timed out {0}: no progress for {1}s", file.Label, timeout);
					request.Abort();
				}
			}
			for (var bundle = m_OpenStage.FirstRunning; bundle != null; bundle = Stage<BundleState>.Next(bundle))
			{
				var request = bundle.WebOpenRequest;
				if (request == null || request.isDone)
				{
					continue;
				}
				if (request.downloadedBytes != bundle.LastProgressBytes)
				{
					bundle.LastProgressBytes = request.downloadedBytes;
					bundle.LastProgressAt = now;
					continue;
				}
				var timeout = (bundle.HasPolicy ? bundle.Policy.Retry : Tuning.Retry).TimeoutSeconds;
				if (timeout > 0 && now - bundle.LastProgressAt > timeout)
				{
					Log.Debug("open from url timed out {0}: no progress for {1}s", bundle.Label, timeout);
					request.Abort();
				}
			}
		}

		void OnDownloaded(FileState file)
		{
			var request = file.Download;
			file.Download = null;
			if (file.AbortedByCancel)
			{
				file.AbortedByCancel = false;
				if (request.result != UnityWebRequest.Result.Success)
				{
					// 途中のファイルは Unity が消す。打ち切った後に求められていれば取り直す
					Log.Debug("download aborted {0}, wanted again {1}", file.Label, file.HasWaiters);
					request.Dispose();
					file.Status = BundleStatus.Missing;
					file.Attempts = 0;
					file.Rounds = 0;
					EnqueueDownload(file);
					return;
				}
			}
			string error = null;
			long code = request.responseCode;
			var requestResult = request.result;
			var retryable = true;
			string retryAfter = null;
			try
			{
				if (InjectFailure(file.DownloadUrl, out var forced))
				{
					error = "failed by fault injection";
					code = forced;
				}
				else
				{
					InjectTruncation(file.DownloadUrl, file.DownloadPart);
				}
				if (error == null && request.result != UnityWebRequest.Result.Success)
				{
					error = request.error ?? "network error";
					retryAfter = request.GetResponseHeader("Retry-After");
				}
				if (error == null && file.Bytes > 0 && new FileInfo(file.DownloadPart).Length != file.Bytes)
				{
					error = "size differs from the catalog";
				}
				if (error == null)
				{
					var path = Path.Combine(m_Setup.CacheRoot, file.FileName);
					if (File.Exists(path))
					{
						File.Delete(path);
					}
					File.Move(file.DownloadPart, path);
				}
			}
			catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
			{
				// 保存の失敗（空き容量不足、権限が無いなど）は再試行しない
				error = exception.Message;
				retryable = false;
				RaiseError(AssetchelErrorKind.Storage, file.Label, exception, file.DownloadUrl, file.Attempts + 1);
			}
			catch (Exception exception)
			{
				error = exception.Message;
			}
			finally
			{
				request.Dispose();
				if (error != null)
				{
					try
					{
						if (File.Exists(file.DownloadPart))
						{
							File.Delete(file.DownloadPart);
						}
					}
					catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
					{
						// 途中のファイルは次の取得が上書きするので、消せなくても続ける
						Log.Warning("cannot delete the partial file: {0}", exception.Message);
					}
				}
			}

			if (error == null)
			{
				if (file is BundleState)
				{
					BundlesDownloaded++;
				}
				m_CachedFiles.Add(file.FileName);
				file.Status = BundleStatus.Local;
				Log.Debug("downloaded {0}", file.Label);
				file.Attempts = 0;
				file.Rounds = 0;
				AfterLocal(file);
				return;
			}

			RetryOrFail(file, error, code, retryAfter, retryable, requestResult);
		}

		/// <summary>取得（WebMode では URL から開く処理）の失敗を、再試行・問い合わせ・失敗のどれかに回す。</summary>
		void RetryOrFail(FileState file, string error, long code, string retryAfter, bool retryable, UnityWebRequest.Result? requestResult)
		{
			file.Status = BundleStatus.Missing;
			var policy = file.HasPolicy ? file.Policy : new DownloadPolicy { Handling = Tuning.DownloadErrors, Retry = Tuning.Retry };
			var hook = file.BatchPrompt?.Handler ?? RetryHandler;
			// 同梱から写すのは端末の中のことなので、未接続を待たない
			var outcome = RetryRule.Decide(retryable, code, retryAfter, file.CopyFrom == null && IsOffline, policy.Handling, policy.Retry, ref file.Attempts, file.Rounds,
				hook != null, ErrorHandler != null, file.HasWaiters, m_Random);
			var exceptionOut = new AssetBundleLoadException(file.Label, $"Download failed ({error})");
			var attempt = outcome.Attempt;
			RaiseError(AssetchelErrorKind.Download, file.Label, exceptionOut, file.DownloadUrl, attempt, code, outcome.WillRetry, outcome.Offline, requestResult);
			var delay = outcome.Delay;
			if (outcome.Implicit)
			{
				file.WaitingForNetwork = outcome.Offline;
				ScheduleRetry(file, delay);
				return;
			}
			if (outcome.Explicit)
			{
				file.AnswerRetryDelay = delay;
				file.AwaitingAnswer = true;
				JoinRetry(file.BatchPrompt, file, new AssetchelError
				{
					Kind = AssetchelErrorKind.Download,
					Subject = file.Label,
					Url = file.DownloadUrl,
					Attempt = attempt,
					ResponseCode = code,
					Exception = exceptionOut,
					WillRetry = true,
					RequestResult = requestResult,
					FreeStorageBytes = FreeStorageBytes(AssetchelErrorKind.Download, file.Label),
				});
				return;
			}
			if (outcome.Ask)
			{
				Ask(file, ErrorHandler, new AssetchelError
				{
					Kind = AssetchelErrorKind.Download,
					Subject = file.Label,
					Url = file.DownloadUrl,
					Attempt = file.Attempts,
					ResponseCode = code,
					Exception = exceptionOut,
					RequestResult = requestResult,
					FreeStorageBytes = FreeStorageBytes(AssetchelErrorKind.Download, file.Label),
				});
				return;
			}
			file.Attempts = 0;
			file.Rounds = 0;
			FailFile(file, exceptionOut);
		}

		void ScheduleRetry(FileState file, double delay)
		{
			file.NextAttemptAt = Time.realtimeSinceStartupAsDouble + delay;
			m_RetryWait.Add(file);
			Log.Debug("retry {0} in {1:F1}s{2}", file.Label, delay, file.WaitingForNetwork ? " after the network is back" : "");
		}

		/// <summary>
		/// 返事を待っている問い合わせがあればそれに加え、無ければ作って口を呼ぶ。
		/// <paramref name="file"/> が null なら、エラーだけを加える（目録の取得）。
		/// </summary>
		public AssetchelRetryRequest JoinRetry(RetryPrompt prompt, FileState file, AssetchelError error)
		{
			prompt ??= m_RetryPrompt;
			var current = prompt.Current;
			if (current != null && current.TryAdd(file, error))
			{
				Log.Debug("join the retry request: {0}", error?.Subject);
				current.RaiseAdded(error);
				return current;
			}
			Log.Debug("ask the retry handler: {0}", error?.Subject);
			var request = new AssetchelRetryRequest(m_AnswerGate, OnRetryAnswered);
			request.TryAdd(file, error);
			prompt.Current = request;
			try
			{
				(prompt.Handler ?? RetryHandler)(request);
			}
			catch (Exception exception)
			{
				Log.Error("{0}", exception);
				request.Abort();
			}
			return request;
		}

		/// <summary><see cref="m_AnswerGate"/> の中で呼ばれる。</summary>
		void OnRetryAnswered(AssetchelRetryRequest request, bool retry)
		{
			m_Answers.Add((null, request, retry));
		}

		/// <summary>返事を待つ間は、そのファイルの取得だけを止める。</summary>
		void Ask(FileState file, Func<AssetchelError, ValueTask<bool>> handler, AssetchelError error)
		{
			Log.Debug("ask the error handler: {0}", file.Label);
			file.AwaitingAnswer = true;
			ValueTask<bool> answer;
			try
			{
				answer = handler(error);
			}
			catch (Exception exception)
			{
				Log.Error("{0}", exception);
				answer = new ValueTask<bool>(false);
			}
			if (answer.IsCompleted)
			{
				Answer(file, answer.IsCompletedSuccessfully && answer.Result);
				return;
			}
			answer.AsTask().ContinueWith(task => Answer(file, task.Status == TaskStatus.RanToCompletion && task.Result),
				TaskScheduler.Default);
		}

		void Answer(FileState file, bool retry)
		{
			lock (m_AnswerGate)
			{
				m_Answers.Add((file, null, retry));
			}
		}

		void ProcessAnswers()
		{
			if (m_Answers.Count == 0)
			{
				return;
			}
			List<(FileState File, AssetchelRetryRequest Request, bool Retry)> answers;
			lock (m_AnswerGate)
			{
				answers = m_Answers;
				m_Answers = m_AnswersBack;
				m_AnswersBack = answers;
			}
			foreach (var (file, request, retry) in answers)
			{
				if (request != null)
				{
					AnswerRetry(request, retry);
					continue;
				}
				Log.Debug("error handler answered {0}: retry {1}", file.Label, retry);
				file.AwaitingAnswer = false;
				file.Attempts = 0;
				file.Rounds = 0;
				file.WaitingForNetwork = false;
				if (retry)
				{
					EnqueueDownload(file);
				}
				else
				{
					FailFile(file, new AssetBundleLoadException(file.Label, "Download failed (aborted by the error handler)"));
				}
			}
			answers.Clear();
		}

		void AnswerRetry(AssetchelRetryRequest request, bool retry)
		{
			Log.Debug("retry handler answered: retry {0}, files {1}", retry, request.Files.Count);
			foreach (var file in request.Files)
			{
				file.AwaitingAnswer = false;
				var delay = file.AnswerRetryDelay;
				file.AnswerRetryDelay = -1;
				if (retry)
				{
					file.Rounds++;
					file.Attempts = 0;
					ScheduleRetry(file, Math.Max(delay, 0));
				}
				else
				{
					file.Attempts = 0;
					file.Rounds = 0;
					FailFile(file, new AssetBundleLoadException(file.Label, "Download failed (aborted by the retry handler)"));
				}
			}
			request.Files.Clear();
		}

		void PromoteRetries()
		{
			if (m_RetryWait.Count == 0)
			{
				return;
			}
			var now = Time.realtimeSinceStartupAsDouble;
			for (var i = 0; i < m_RetryWait.Count; i++)
			{
				var file = m_RetryWait[i];
				if (now < file.NextAttemptAt)
				{
					continue;
				}
				if (file.WaitingForNetwork)
				{
					if (IsOffline)
					{
						continue;
					}
					file.WaitingForNetwork = false;
				}
				file.NextAttemptAt = -1;
				m_RetryWait.RemoveAt(i--);
				EnqueueDownload(file);
			}
		}

		void AfterLocal(FileState file)
		{
			if (file is BundleState bundle && bundle.Waiting.Count > 0)
			{
				EnqueueOpen(bundle);
			}
			NotifyLocalWaiters(file, null);
			ForgetPolicyIfUnwanted(file);
		}

		void FailFile(FileState file, Exception error)
		{
			if (file is BundleState bundle)
			{
				FailBundle(bundle, error);
			}
			else
			{
				NotifyLocalWaiters(file, error);
				ForgetPolicyIfUnwanted(file);
			}
		}

		void NotifyLocalWaiters(FileState file, Exception error)
		{
			if (file.LocalWaiters.Count == 0)
			{
				return;
			}
			foreach (var waiter in file.LocalWaiters)
			{
				m_Deliveries.Add(new Delivery { Callback = waiter, Error = error });
			}
			file.LocalWaiters.Clear();
		}

		/// <summary>
		/// 手元にあればその場で返る。取り消されるか持ち主が破棄されたら取り消しとして返し、待つ者が居なくなれば取得も打ち切る。
		/// </summary>
		public ValueTask WaitLocal(FileState file, in AssetLoadOptions options, Func<bool> isOwnerAlive)
		{
			if (IsLocalStatus(file))
			{
				return default;
			}
			var signal = SignalRequest.Rent();
			BeginWaitLocal(file, signal.Callback, options);
			if (options.Cancellation.CanBeCanceled || isOwnerAlive != null)
			{
				m_LocalWaits.Add(new LocalWait
				{
					File = file,
					Signal = signal,
					Generation = signal.Generation,
					Cancellation = options.Cancellation,
					IsOwnerAlive = isOwnerAlive,
				});
			}
			return signal.Task;
		}

		struct LocalWait
		{
			public FileState File;
			public SignalRequest Signal;
			public int Generation;
			public System.Threading.CancellationToken Cancellation;
			public Func<bool> IsOwnerAlive;
		}

		readonly List<LocalWait> m_LocalWaits = new List<LocalWait>();

		void CheckLocalWaits()
		{
			for (var i = m_LocalWaits.Count - 1; i >= 0; i--)
			{
				var wait = m_LocalWaits[i];
				var signal = wait.Signal;
				if (signal.Generation != wait.Generation || !wait.File.LocalWaiters.Contains(signal.Callback))
				{
					m_LocalWaits.RemoveAt(i);
					continue;
				}
				string reason = null;
				if (wait.Cancellation.IsCancellationRequested)
				{
					reason = "Cancelled: " + wait.File.Label;
				}
				else if (wait.IsOwnerAlive != null && !wait.IsOwnerAlive())
				{
					reason = "The owner was destroyed: " + wait.File.Label;
				}
				if (reason == null)
				{
					continue;
				}
				m_LocalWaits.RemoveAt(i);
				EndWaitLocal(wait.File, signal.Callback);
				AbortUnwanted(wait.File);
				m_Deliveries.Add(new Delivery { Request = signal, Error = new OperationCanceledException(reason) });
			}
		}

		/// <summary>開いている・開いている途中・閉じている途中も手元にある。</summary>
		public static bool IsLocalStatus(FileState file)
		{
			return file.Status == BundleStatus.Local || file.Status == BundleStatus.Open
				|| file.Status == BundleStatus.Opening || file.Status == BundleStatus.Closing;
		}

		/// <summary>来たら null、失敗したら理由を渡して <paramref name="callback"/> を呼ぶ。</summary>
		public void BeginWaitLocal(FileState file, Action<Exception> callback, in AssetLoadOptions options, RetryPrompt batchPrompt = null)
		{
			if (batchPrompt != null)
			{
				file.BatchPrompt = batchPrompt;
			}
			if (!file.HasPolicy)
			{
				file.Policy = PolicyFor(options);
				file.HasPolicy = true;
			}
			RaisePriority(file, options.Priority);
			file.LocalWaiters.Add(callback);
			EnqueueDownload(file);
		}

		/// <summary>ほかに待つ者がいなければ、まだ始めていない取得は始めない。</summary>
		public void EndWaitLocal(FileState file, Action<Exception> callback, RetryPrompt batchPrompt = null)
		{
			file.LocalWaiters.Remove(callback);
			if (batchPrompt != null && file.BatchPrompt == batchPrompt)
			{
				file.BatchPrompt = null;
				// 一括ダウンロードの問い合わせは、それをやめた側にしか見えない。答えを待ったままにすると、後の読み込みが止まる
				if (file.AwaitingAnswer && batchPrompt.Current != null && batchPrompt.Current.TryRemove(file))
				{
					file.AwaitingAnswer = false;
					file.AnswerRetryDelay = -1;
					file.Attempts = 0;
					file.Rounds = 0;
					EnqueueDownload(file);
				}
			}
			ForgetPolicyIfUnwanted(file);
		}

		/// <summary>取得中でなければ 0。</summary>
		public static long ReceivedBytes(FileState file)
		{
			return file.Download != null ? (long)file.Download.downloadedBytes : 0;
		}

		public bool TryGetRaw(string key, out RawState raw)
		{
			raw = null;
			return m_Registry.TryResolveRaw(key, m_Variants, out var info) && m_Raws.TryGetValue(info, out raw);
		}

		public bool IsRawLocal(RawState raw)
		{
			return !WebMode && raw.Status == BundleStatus.Local;
		}

		public bool AllowsRawDownload(RawState raw, in AssetLoadOptions options)
		{
			// 同梱から写すものは、取得を許さない設定でも写す
			return raw.CopyFrom != null || AllowsDownload(options, raw.Package);
		}

		public string RawLocalPath(RawState raw)
		{
			return LocalPath(raw);
		}

		public string RawUrl(RawState raw)
		{
			return RemoteFor(raw.Package) + "/" + raw.FileName;
		}

		public IAssetchelCrypto RawCrypto(RawState raw) => RequireCrypto(raw.Package);
	}
}