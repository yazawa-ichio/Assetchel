using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Networking;

namespace Assetchel
{
	internal enum BundleStatus
	{
		Missing,
		Downloading,

		/// <summary>手元にあり、開いていない。</summary>
		Local,
		Opening,
		Open,
		Closing,
	}

	internal abstract class FileState : StageItem
	{
		public abstract string FileName { get; }
		public long Bytes;
		public bool Encrypted;
		public string Package;
		public bool Builtin;

		/// <summary>照合に通った時刻（<c>Time.realtimeSinceStartupAsDouble</c>）。通っていなければ負。起動をまたいでは覚えない。</summary>
		public double VerifiedAt = -1;
		public BundleStatus Status;

		/// <summary>待つ者の優先度の最大。最初に求めた要求の優先度で決め、待つ者が居なくなったら決め直す。</summary>
		public int Priority;
		public bool HasPriority;
		public bool Queued;

		public UnityWebRequest Download;
		public string DownloadUrl;
		public string DownloadPart;
		/// <summary>今の組の中での失敗の数（暗黙の再試行を数える）。</summary>
		public int Attempts;

		/// <summary>明示の再試行で始めた組の数。</summary>
		public int Rounds;
		public double NextAttemptAt = -1;
		public double LastProgressAt;
		public ulong LastProgressBytes;
		public double FaultReadyAt;
		public bool AwaitingAnswer;
		public bool Redownloaded;

		/// <summary>明示の再試行が許されたときに、再試行まで待つ時間。</summary>
		public double AnswerRetryDelay = -1;

		/// <summary>つながるまで再試行を待つ。回数には数えない。</summary>
		public bool WaitingForNetwork;

		/// <summary>一括ダウンロードの明示の再試行の問い合わせ先。null なら全体のもの。</summary>
		public RetryPrompt BatchPrompt;

		/// <summary>最初にこのファイルを求めた読み込みの規則。待つ者が居なくなったら捨てる。</summary>
		public DownloadPolicy Policy;
		public bool HasPolicy;

		/// <summary>待つ者が全部取り消して打ち切った。失敗としては扱わない。</summary>
		public bool AbortedByCancel;

		/// <summary>
		/// 同梱の置き場（URL）から写すときの元。端末の中のことなので、手元にある扱い（取得を許さない設定でも写す、未接続を待たない）にする。
		/// </summary>
		public string CopyFrom;

		/// <summary>手元に来たら null、失敗したら理由を渡して呼ぶ。</summary>
		public readonly List<Action<Exception>> LocalWaiters = new List<Action<Exception>>();

		public abstract string Label { get; }
		public abstract bool HasWaiters { get; }
	}

	internal sealed class BundleState : FileState
	{
		public override string FileName => Info.FileName;

		public BundleInfo Info;
		public int RefCount;

		public AssetBundle Bundle;
		public Stream Stream;
		public AssetBundleCreateRequest OpenRequest;
		public UnityWebRequest WebOpenRequest;

		/// <summary>URL の同梱の置き場（APK の中）から、暗号化したバンドルをメモリに読んでいる途中。</summary>
		public UnityWebRequest BuiltinRead;
		public AssetBundleUnloadOperation CloseRequest;

		/// <summary>開けたら照合済みとして覚える。</summary>
		public bool VerifyingCrc;

		/// <summary>閉じ待ちは開いている間に並ぶので、段とは別に持つ。</summary>
		public BundleState CloseWaitPrev;
		public BundleState CloseWaitNext;
		public bool InCloseWait;

		/// <summary>開いている間に 1 つでも「残す」が使ったら立つ。</summary>
		public bool KeepObjects;

		/// <summary>数が 0 になった時刻。閉じ待ちでなければ負。</summary>
		public double ReleasedAt = -1;

		/// <summary>0 になるまで閉じない。</summary>
		public int ActiveReads;

		/// <summary>一覧ごと入れ替えて回すので readonly にしない。</summary>
		public List<AssetJob> Waiting = new List<AssetJob>();

		/// <summary>このバンドルを主とする読み込み済みの表のキー。閉じたら消す。</summary>
		public readonly List<(EntryInfo Entry, Type Type)> Cached = new List<(EntryInfo, Type)>();

		public override string Label => Info.Name;
		public override bool HasWaiters => Waiting.Count > 0 || RefCount > 0 || LocalWaiters.Count > 0;

		public bool OpenDone => OpenRequest != null ? OpenRequest.isDone : WebOpenRequest == null || WebOpenRequest.isDone;
	}

	internal sealed class RawState : FileState
	{
		public override string FileName => Info.FileName;

		public RawInfo Info;

		public override string Label => "raw:" + Info.Key;
		public override bool HasWaiters => LocalWaiters.Count > 0;
	}

	internal sealed class AssetJob : StageItem
	{
		public EntryInfo Entry;

		/// <summary>null なら、バンドルを開くところまで（シーン）。</summary>
		public Type Type;

		public BundleState[] Bundles;
		public int PendingBundles;
		public int Priority;
		public bool Queued;
		public AssetBundleRequest Operation;
		public readonly List<Request> Requests = new List<Request>();

		public void Reset()
		{
			Entry = null;
			Type = null;
			Bundles = null;
			PendingBundles = 0;
			Priority = 0;
			Queued = false;
			Operation = null;
			Requests.Clear();
		}
	}

	/// <summary>
	/// 全体で 1 つと、一括ダウンロードごとに 1 つ持つ。返事を待つ間に組を使い切った取得は、同じ問い合わせに加わる。
	/// </summary>
	internal sealed class RetryPrompt
	{
		/// <summary>null なら全体の口（<see cref="AssetLoader.RetryHandler"/>）。</summary>
		public Action<AssetchelRetryRequest> Handler;

		/// <summary>返事の後に失敗したものは、新しい問い合わせを作る。</summary>
		public AssetchelRetryRequest Current;
	}

	/// <summary>シーンが閉じたら手放す。</summary>
	internal sealed class SceneOwner
	{
		public UnityEngine.SceneManagement.Scene Scene;

		public override string ToString()
		{
			return "Scene " + Scene.name;
		}
	}
}