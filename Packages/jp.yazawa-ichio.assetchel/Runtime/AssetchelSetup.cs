using System;
using System.Collections.Generic;
using Assetchel.Logger;
using UnityEngine;
using UnityEngine.Networking;

namespace Assetchel
{
	/// <summary><see cref="AssetLoader.InitializeAsync"/> に渡す置き場と、差し込み口。</summary>
	public sealed class AssetchelSetup
	{
		/// <summary>最初に連結するパッケージ。目録は置き場の <c>&lt;パッケージ&gt;.version</c> から引く。</summary>
		public string Package = "base";

		/// <summary>同梱したバンドルの置き場。ここにあるものは最初から手元にある扱い。null なら無し。</summary>
		public string BuiltinRoot;

		/// <summary>取得したバンドルの置き場。</summary>
		public string CacheRoot;

		/// <summary>取得元の URL。末尾に / は付けない。null なら取得しない。</summary>
		public string RemoteBaseUrl;

		/// <summary>暗号化したものを開く口。後から連結するパッケージは <see cref="AssetPackageSource.Crypto"/> で別のものにできる。</summary>
		public IAssetchelCrypto Crypto;

		/// <summary>取得元への要求の全部に付けるヘッダー（名前と値）。<see cref="PrepareRequest"/> より前に付ける。</summary>
		public IReadOnlyDictionary<string, string> Headers;

		/// <summary>取得の要求を送る前に呼ぶ。<see cref="Headers"/> を付けた後に呼ぶので、上書きもできる。</summary>
		public Action<UnityWebRequest, AssetchelRequestInfo> PrepareRequest;

		/// <summary>
		/// サーバーの証明書を確かめる。true で受け入れる。null なら OS の検証に任せる。
		/// メインスレッドから呼ばれるとは限らない。例外を投げたら受け入れない。
		/// </summary>
		public Func<AssetchelCertificateQuery, bool> ValidateCertificate;

		/// <summary>
		/// 空き容量（バイト）を返す。分からなければ null を返す。
		/// 指定が無ければ、Android は StatFs、Windows のスタンドアロンと Editor は GetDiskFreeSpaceEx、ほかは DriveInfo で取る（iOS は取らない。DriveInfo は IL2CPP では取れないので、UWP などでは null になる）。
		/// </summary>
		public Func<AssetchelStorageQuery, long?> FreeStorageProvider;

		/// <summary>調整値。null なら <see cref="Config"/>、それも無ければ既定。</summary>
		public AssetchelTuning Tuning;

		/// <summary>実行時の設定アセット。今のプラットフォームの値を使う。</summary>
		public AssetchelRuntimeConfig Config;

		/// <summary>
		/// ファイルを手元に置かず、取得元の URL から直接開く（WebGL 向け）。null なら WebGL のときだけ有効。
		/// この形では暗号化したバンドルを開けず、前もっての取得（<c>DownloadAsync</c>）もできない。
		/// </summary>
		public bool? WebMode;

		internal void Prepare(UnityWebRequest request, AssetchelRequestInfo info)
		{
			if (Headers != null)
			{
				foreach (var pair in Headers)
				{
					request.SetRequestHeader(pair.Key, pair.Value);
				}
			}
			if (ValidateCertificate != null)
			{
				request.certificateHandler = new AssetchelCertificateHandler(ValidateCertificate, request.url, info);
			}
			PrepareRequest?.Invoke(request, info);
		}
	}

	/// <summary>証明書の問い合わせ。<see cref="AssetchelSetup.ValidateCertificate"/> に渡す。</summary>
	public readonly struct AssetchelCertificateQuery
	{
		public AssetchelCertificateQuery(string url, AssetchelRequestInfo request, byte[] certificate)
		{
			Url = url;
			Request = request;
			Certificate = certificate;
		}

		public string Url { get; }

		/// <summary>何を取る要求か。</summary>
		public AssetchelRequestInfo Request { get; }

		/// <summary>サーバーの証明書（DER 形式のバイト列）。</summary>
		public byte[] Certificate { get; }
	}

	internal sealed class AssetchelCertificateHandler : CertificateHandler
	{
		readonly Func<AssetchelCertificateQuery, bool> m_Validate;
		readonly string m_Url;
		readonly AssetchelRequestInfo m_Info;

		public AssetchelCertificateHandler(Func<AssetchelCertificateQuery, bool> validate, string url, AssetchelRequestInfo info)
		{
			m_Validate = validate;
			m_Url = url;
			m_Info = info;
		}

		protected override bool ValidateCertificate(byte[] certificateData) => Validate(certificateData);

		internal bool Validate(byte[] certificateData)
		{
			try
			{
				return m_Validate(new AssetchelCertificateQuery(m_Url, m_Info, certificateData));
			}
			catch (Exception exception)
			{
				Log.Error("{0}", exception);
				return false;
			}
		}
	}

	/// <summary>空き容量の問い合わせ。<see cref="AssetchelSetup.FreeStorageProvider"/> に渡す。</summary>
	public readonly struct AssetchelStorageQuery
	{
		public AssetchelStorageQuery(string root, AssetchelErrorKind kind, string subject)
		{
			Root = root;
			Kind = kind;
			Subject = subject;
		}

		/// <summary>取得した置き場（<see cref="AssetchelSetup.CacheRoot"/>）のパス。</summary>
		public string Root { get; }

		/// <summary>何の失敗で問い合わせたか（ダウンロードか保存）。</summary>
		public AssetchelErrorKind Kind { get; }

		/// <summary>何についての失敗か（バンドル名、生データのキー、パッケージ名など）。</summary>
		public string Subject { get; }
	}

	public enum AssetchelRequestKind
	{
		/// <summary>パッケージの版のファイル。</summary>
		Version,

		Catalog,

		Bundle,
		Raw,
	}

	public readonly struct AssetchelRequestInfo
	{
		public AssetchelRequestInfo(AssetchelRequestKind kind, string package, string fileName, string bundle, string key)
		{
			Kind = kind;
			Package = package;
			FileName = fileName;
			Bundle = bundle;
			Key = key;
		}

		public AssetchelRequestKind Kind { get; }
		public string Package { get; }
		public string FileName { get; }

		/// <summary>バンドルの名前（ハッシュを付ける前）。バンドルでなければ null。</summary>
		public string Bundle { get; }

		/// <summary>
		/// 取得のきっかけになったキー。バンドルは最初に求めた読み込みのキーになる。
		/// 目録と、パッケージの一括取得（<see cref="AssetLoader.DownloadAsync"/>）では null。
		/// </summary>
		public string Key { get; }
	}
}