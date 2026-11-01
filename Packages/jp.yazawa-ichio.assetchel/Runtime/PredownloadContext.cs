using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assetchel
{
	public enum PredownloadState
	{
		NotStarted,
		Running,

		/// <summary><see cref="PredownloadContext.RunAsync"/> を呼び直すと続きから取る。</summary>
		Failed,

		/// <summary>呼び直すと続きから取る。</summary>
		Cancelled,

		Completed,
	}

	/// <summary>
	/// 失敗や取り消しの後も、同じ context で呼び直すと続きから取る。メインスレッドから使う。
	/// </summary>
	public sealed class PredownloadContext
	{
		readonly AssetchelRuntime m_Runtime;
		readonly int m_PackagesVersion;
		readonly FileState[] m_Files;
		readonly bool[] m_Done;
		readonly Action<Exception>[] m_Callbacks;
		readonly RetryPrompt m_Prompt = new RetryPrompt();
		long m_DoneBytes;
		int m_DoneFiles;
		int m_Remaining;
		Exception m_Failure;
		TaskCompletionSource<bool> m_Run;
		int m_RunCount;
		CancellationTokenRegistration m_Cancellation;
		IProgress<AssetDownloadProgress> m_Progress;

		internal PredownloadContext(AssetchelRuntime runtime, List<FileState> files)
		{
			m_Runtime = runtime;
			m_PackagesVersion = runtime.PackagesVersion;
			m_Files = files.ToArray();
			m_Done = new bool[m_Files.Length];
			m_Callbacks = new Action<Exception>[m_Files.Length];
			foreach (var file in m_Files)
			{
				TotalBytes += file.Bytes;
			}
			State = m_Files.Length == 0 ? PredownloadState.Completed : PredownloadState.NotStarted;
		}

		public PredownloadState State { get; private set; }

		/// <summary>最後に失敗した理由。失敗していなければ null。</summary>
		public Exception Error { get; private set; }

		/// <summary>作った時点で手元に無かったファイルの合計。変わらない。</summary>
		public long TotalBytes { get; }

		public int TotalFiles => m_Files.Length;
		public int DownloadedFiles => m_DoneFiles;

		/// <summary>取得中のファイルの受信済みの量も含む。</summary>
		public long DownloadedBytes
		{
			get
			{
				var bytes = m_DoneBytes;
				if (State == PredownloadState.Running)
				{
					for (var i = 0; i < m_Files.Length; i++)
					{
						if (!m_Done[i])
						{
							bytes += Math.Min(AssetchelRuntime.ReceivedBytes(m_Files[i]), m_Files[i].Bytes);
						}
					}
				}
				return bytes;
			}
		}

		/// <summary>0〜1。</summary>
		public float Progress => TotalBytes == 0 ? 1f : (float)((double)DownloadedBytes / TotalBytes);

		/// <summary>1 つでも取れなければ、ほかを取り終えてから失敗する（取れた分は残る）。</summary>
		/// <param name="progress">ファイルが 1 つ取れ終わるたびに呼ぶ。</param>
		/// <param name="retryHandler">null なら <see cref="AssetLoader.RetryHandler"/>（問い合わせはこの一括ダウンロードで別にする）。</param>
		public ValueTask RunAsync(AssetLoadOptions options = default, IProgress<AssetDownloadProgress> progress = null,
			Action<AssetchelRetryRequest> retryHandler = null)
		{
			if (State == PredownloadState.Completed)
			{
				return default;
			}
			if (State == PredownloadState.Running)
			{
				throw new InvalidOperationException("The predownload is already running");
			}
			if (!ReferenceEquals(AssetLoader.CurrentRuntime, m_Runtime))
			{
				throw new InvalidOperationException("Assetchel was shut down or reinitialized after this predownload was created");
			}
			// 更新や削除で表から外れたファイルの状態を持っているので、取っても新しい版のファイルにならない
			if (m_Runtime.PackagesVersion != m_PackagesVersion)
			{
				throw new InvalidOperationException("Packages were updated or removed after this predownload was created. Create a new one.");
			}

			State = PredownloadState.Running;
			var run = ++m_RunCount;
			m_Prompt.Handler = retryHandler;
			Error = null;
			m_Failure = null;
			m_Progress = progress;
			m_Run = new TaskCompletionSource<bool>();
			m_Remaining = 0;
			for (var i = 0; i < m_Files.Length; i++)
			{
				if (m_Done[i])
				{
					continue;
				}
				if (AssetchelRuntime.IsLocalStatus(m_Files[i]))
				{
					MarkDone(i);
					continue;
				}
				m_Remaining++;
			}
			if (m_Remaining == 0)
			{
				Finish();
				return default;
			}
			for (var i = 0; i < m_Files.Length; i++)
			{
				if (!m_Done[i])
				{
					// 実行ごとに作り直す。前の実行で積まれたままの通知が、この実行の数を狂わせないように
					var index = i;
					m_Callbacks[i] = error => OnFileFinished(run, index, error);
					m_Runtime.BeginWaitLocal(m_Files[i], m_Callbacks[i], options, m_Prompt);
				}
			}
			if (options.Cancellation.CanBeCanceled)
			{
				// 取り消しはメインスレッドで行う。同期コンテキストの登録は呼んだ側を待たせ、登録を外す処理と待ち合って止まりうるので、
				// 待たせずに積む。積んだ後に呼び直されていたら、新しい実行は取り消さない
				var context = SynchronizationContext.Current;
				m_Cancellation = options.Cancellation.Register(() =>
				{
					if (context == null || SynchronizationContext.Current == context)
					{
						CancelRun(run);
					}
					else
					{
						context.Post(_ => CancelRun(run), null);
					}
				});
			}
			return new ValueTask(m_Run.Task);
		}

		void CancelRun(int run)
		{
			if (run == m_RunCount)
			{
				Cancel();
			}
		}

		/// <summary>取得中のファイルは取り終えて手元に残る。</summary>
		public void Cancel()
		{
			if (State != PredownloadState.Running)
			{
				return;
			}
			for (var i = 0; i < m_Files.Length; i++)
			{
				if (!m_Done[i])
				{
					m_Runtime.EndWaitLocal(m_Files[i], m_Callbacks[i], m_Prompt);
				}
			}
			m_Failure = new OperationCanceledException("The predownload was cancelled");
			m_Remaining = 0;
			Finish();
		}

		void OnFileFinished(int run, int index, Exception error)
		{
			if (State != PredownloadState.Running || run != m_RunCount || m_Done[index])
			{
				return;
			}
			if (error == null)
			{
				MarkDone(index);
				m_Progress?.Report(new AssetDownloadProgress(m_DoneFiles, m_Files.Length, m_DoneBytes, TotalBytes));
			}
			else
			{
				m_Failure ??= error;
			}
			m_Remaining--;
			if (m_Remaining == 0)
			{
				Finish();
			}
		}

		void MarkDone(int index)
		{
			if (m_Done[index])
			{
				return;
			}
			m_Done[index] = true;
			m_DoneFiles++;
			m_DoneBytes += m_Files[index].Bytes;
		}

		void Finish()
		{
			foreach (var file in m_Files)
			{
				if (file.BatchPrompt == m_Prompt)
				{
					file.BatchPrompt = null;
				}
			}
			m_Cancellation.Dispose();
			m_Cancellation = default;
			m_Progress = null;
			var run = m_Run;
			if (m_Failure == null)
			{
				State = PredownloadState.Completed;
				run?.TrySetResult(true);
				return;
			}
			Error = m_Failure;
			if (m_Failure is OperationCanceledException)
			{
				State = PredownloadState.Cancelled;
				run?.TrySetCanceled();
			}
			else
			{
				State = PredownloadState.Failed;
				run?.TrySetException(m_Failure);
			}
		}
	}
}