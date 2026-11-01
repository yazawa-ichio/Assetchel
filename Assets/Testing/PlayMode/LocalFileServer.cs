using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Assetchel.Tests
{
	/// <summary>
	/// テスト用の静的ファイル配信。指定したフォルダを 127.0.0.1 の空きポートで配る。
	/// </summary>
	/// <remarks>
	/// <c>HttpListener</c> は Windows で URL の予約が要る場合があるので、<c>TcpListener</c> で
	/// 必要な分だけ書く。GET と Range（先頭からの再開）に応え、それ以外は 404 か 400 を返す。
	/// 要求数と配った量を数えておき、2 回目の更新で何も取らないことを確かめる材料にする。
	/// </remarks>
	sealed class LocalFileServer : IDisposable
	{
		volatile string m_Root;
		readonly TcpListener m_Listener;
		readonly Thread m_Thread;
		volatile bool m_Stopped;
		int m_Requests;
		long m_ServedBytes;

		public string BaseUrl { get; }

		/// <summary>配る置き場。差し替えると次の要求から効く。版の更新を試すのに使う。</summary>
		public string Root
		{
			get => m_Root;
			set => m_Root = Path.GetFullPath(value);
		}
		public int Requests => m_Requests;

		/// <summary>要求に要るヘッダーの行（例: <c>X-Test: yes</c>）。無ければ 403 で断る。null なら見ない。</summary>
		public volatile string RequiredHeader;
		public long ServedBytes => Interlocked.Read(ref m_ServedBytes);

		/// <param name="port">0 なら空きポート。Addressables のように URL をビルドに焼き込む方式では固定する。</param>
		public LocalFileServer(string root, int port = 0)
		{
			m_Root = Path.GetFullPath(root);
			m_Listener = new TcpListener(IPAddress.Loopback, port);
			m_Listener.Start();
			var bound = ((IPEndPoint)m_Listener.LocalEndpoint).Port;
			BaseUrl = $"http://127.0.0.1:{bound}";
			m_Thread = new Thread(Loop) { IsBackground = true, Name = "LocalFileServer" };
			m_Thread.Start();
		}

		public void ResetCounters()
		{
			m_Requests = 0;
			Interlocked.Exchange(ref m_ServedBytes, 0);
		}

		void Loop()
		{
			while (!m_Stopped)
			{
				TcpClient client;
				try
				{
					client = m_Listener.AcceptTcpClient();
				}
				catch (Exception)
				{
					break;
				}
				ThreadPool.QueueUserWorkItem(_ => Serve(client));
			}
		}

		void Serve(TcpClient client)
		{
			using (client)
			using (var stream = client.GetStream())
			{
				try
				{
					var request = ReadHead(stream);
					if (request == null)
					{
						return;
					}
					Interlocked.Increment(ref m_Requests);
					var lines = request.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
					var parts = lines[0].Split(' ');
					if (parts.Length < 2 || parts[0] != "GET")
					{
						Write(stream, "400 Bad Request", Array.Empty<byte>(), 0, 0, false);
						return;
					}
					var required = RequiredHeader;
					if (required != null && Array.FindIndex(lines, line => string.Equals(line, required, StringComparison.OrdinalIgnoreCase)) < 0)
					{
						Write(stream, "403 Forbidden", Array.Empty<byte>(), 0, 0, false);
						return;
					}
					var relative = Uri.UnescapeDataString(parts[1].Split('?')[0].TrimStart('/'));
					var path = Path.GetFullPath(Path.Combine(m_Root, relative));
					if (!path.StartsWith(m_Root, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
					{
						Write(stream, "404 Not Found", Array.Empty<byte>(), 0, 0, false);
						return;
					}

					long from = 0;
					var partial = false;
					foreach (var line in lines)
					{
						if (line.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase))
						{
							var range = line.Substring("Range: bytes=".Length).Split('-')[0];
							long.TryParse(range, out from);
							partial = true;
						}
					}
					var bytes = File.ReadAllBytes(path);
					if (from > bytes.Length)
					{
						Write(stream, "416 Range Not Satisfiable", Array.Empty<byte>(), 0, 0, false);
						return;
					}
					Write(stream, partial ? "206 Partial Content" : "200 OK", bytes, from, bytes.Length, partial);
					Interlocked.Add(ref m_ServedBytes, bytes.Length - from);
				}
				catch (Exception)
				{
					// 相手が切った場合など。テストの配信なので握りつぶして次へ
				}
			}
		}

		static string ReadHead(NetworkStream stream)
		{
			var buffer = new byte[8192];
			var builder = new StringBuilder();
			while (true)
			{
				var count = stream.Read(buffer, 0, buffer.Length);
				if (count <= 0)
				{
					return null;
				}
				builder.Append(Encoding.ASCII.GetString(buffer, 0, count));
				if (builder.ToString().Contains("\r\n\r\n"))
				{
					return builder.ToString();
				}
			}
		}

		void Write(NetworkStream stream, string status, byte[] body, long from, long total, bool partial)
		{
			var length = body.Length - from;
			var head = new StringBuilder()
				.Append("HTTP/1.1 ").Append(status).Append("\r\n")
				.Append("Content-Type: application/octet-stream\r\n")
				.Append("Content-Length: ").Append(length).Append("\r\n")
				.Append("Accept-Ranges: bytes\r\n")
				.Append("Connection: close\r\n");
			if (partial)
			{
				head.Append("Content-Range: bytes ").Append(from).Append('-').Append(total - 1)
					.Append('/').Append(total).Append("\r\n");
			}
			head.Append("\r\n");
			var headBytes = Encoding.ASCII.GetBytes(head.ToString());
			stream.Write(headBytes, 0, headBytes.Length);
			if (length > 0)
			{
				stream.Write(body, (int)from, (int)length);
			}
			stream.Flush();
		}

		public void Dispose()
		{
			m_Stopped = true;
			try
			{
				m_Listener.Stop();
			}
			catch (Exception)
			{
			}
		}
	}
}