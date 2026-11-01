using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace Assetchel
{
	/// <summary>
	/// Android の StreamingAssets は APK の中にあり、ファイルとしては開けないので URL で読む。読んだものはメモリに置く。
	/// </summary>
	internal static class BuiltinUrl
	{
		public static bool IsUrl(string path)
		{
			return path != null && path.Contains("://");
		}

		/// <summary>同期の初期化向け。無ければ null。</summary>
		public static string ReadText(string url)
		{
			// WebGL ではメインループに戻らないと要求が進まないので、ここで待つと止まったままになる
			if (Application.platform == RuntimePlatform.WebGLPlayer)
			{
				throw new NotSupportedException("WebGL cannot read a URL synchronously. Use InitializeAsync or AddPackageAsync: " + url);
			}
			using var request = UnityWebRequest.Get(url);
			var operation = request.SendWebRequest();
			// 端末の中のファイルなので、待つのは短い
			while (!operation.isDone)
			{
				Thread.Sleep(1);
			}
			return request.result == UnityWebRequest.Result.Success ? request.downloadHandler.text : null;
		}

		/// <summary>無ければ null。</summary>
		public static async ValueTask<string> ReadTextAsync(string url, CancellationToken cancellation)
		{
			using var request = UnityWebRequest.Get(url);
			var operation = request.SendWebRequest();
			while (!operation.isDone)
			{
				await Awaitable.NextFrameAsync(cancellation);
			}
			return request.result == UnityWebRequest.Result.Success ? request.downloadHandler.text : null;
		}

		/// <exception cref="IOException">読めなかった。</exception>
		public static async ValueTask<byte[]> ReadBytesAsync(string url, CancellationToken cancellation)
		{
			using var request = UnityWebRequest.Get(url);
			var operation = request.SendWebRequest();
			while (!operation.isDone)
			{
				await Awaitable.NextFrameAsync(cancellation);
			}
			if (request.result != UnityWebRequest.Result.Success)
			{
				throw new IOException($"Cannot read the built-in file ({request.error}): {url}");
			}
			return request.downloadHandler.data;
		}
	}
}