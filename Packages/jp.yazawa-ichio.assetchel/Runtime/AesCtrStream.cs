using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Assetchel
{
	/// <summary>
	/// AES-CTR で読みながら復号するストリーム。位置を戻せる（<c>AssetBundle.LoadFromStream</c> は好きな位置を読みに行くため）。
	/// 同じ鍵で別の中身に同じ nonce を使い回さないこと。2 つの平文の排他的論理和が取り出せてしまう。
	/// </summary>
	public sealed class AesCtrStream : Stream
	{
		const int BlockSize = 16;

		/// <summary>ファイル先頭に平文で置く nonce の長さ。</summary>
		public const int NonceSize = 8;

		/// <summary>暗号化の呼び出しを、ブロックごとではなくこの数ごとにまとめる。</summary>
		internal const int DefaultBatchBlocks = 256;

		readonly Stream m_Inner;
		readonly KeyStream m_KeyStream;

		/// <summary>読むたびに元のストリームへ問い合わせないよう、自分で数える。</summary>
		long m_Position;

		bool m_Disposed;

		/// <param name="inner">暗号文。先頭に nonce が置いてあること。</param>
		/// <param name="key">鍵。16 / 24 / 32 バイト。</param>
		public AesCtrStream(Stream inner, byte[] key) : this(inner, new AesCtrKey(key), DefaultBatchBlocks)
		{
		}

		internal AesCtrStream(Stream inner, byte[] key, int batchBlocks) : this(inner, new AesCtrKey(key), batchBlocks)
		{
		}

		internal AesCtrStream(Stream inner, AesCtrKey key, int batchBlocks = DefaultBatchBlocks)
		{
			m_Inner = inner ?? throw new ArgumentNullException(nameof(inner));
			if (key == null) { throw new ArgumentNullException(nameof(key)); }

			Span<byte> nonce = stackalloc byte[NonceSize];
			m_Inner.Position = 0;
			if (ReadFully(m_Inner, nonce) != NonceSize)
			{
				throw new InvalidDataException("Cannot read the nonce. The stream may not be encrypted.");
			}
			m_KeyStream = new KeyStream(key, nonce, batchBlocks);
			Position = 0;
		}

		/// <summary>暗号化して書く。nonce は平文から決めるので、同じ中身からは同じ暗号文になる。</summary>
		/// <param name="source">平文。先頭から読めて、位置を戻せること（nonce を決めるために 2 回読む）。</param>
		public static void Encrypt(Stream source, Stream destination, byte[] key)
		{
			if (source == null) { throw new ArgumentNullException(nameof(source)); }
			if (destination == null) { throw new ArgumentNullException(nameof(destination)); }

			var nonce = new byte[NonceSize];
			// 乱数にすると焼くたびに暗号文が変わり、差分更新で毎回取り直しになる。同じ nonce になるのは平文が同じときだけ
			using (var sha = SHA256.Create())
			{
				Buffer.BlockCopy(sha.ComputeHash(source), 0, nonce, 0, NonceSize);
			}
			source.Position = 0;
			destination.Write(nonce, 0, NonceSize);

			using var keyStream = new KeyStream(new AesCtrKey(key), nonce, DefaultBatchBlocks);
			var buffer = ArrayPool<byte>.Shared.Rent(BlockSize * 1024);
			try
			{
				// Read は 16 の倍数でない数を返すことがあるので、ブロック番号ではなくバイト位置で数える
				long position = 0;
				int read;
				while ((read = source.Read(buffer, 0, BlockSize * 1024)) > 0)
				{
					keyStream.Apply(buffer.AsSpan(0, read), position);
					destination.Write(buffer, 0, read);
					position += read;
				}
			}
			finally
			{
				ArrayPool<byte>.Shared.Return(buffer);
			}
		}

		static int ReadFully(Stream stream, Span<byte> target)
		{
			var total = 0;
			int read;
			while (total < target.Length && (read = stream.Read(target.Slice(total))) > 0)
			{
				total += read;
			}
			return total;
		}

		public override bool CanRead => true;
		public override bool CanSeek => true;
		public override bool CanWrite => false;
		public override long Length => m_Inner.Length - NonceSize;

		public override long Position
		{
			get => m_Position;
			set
			{
				m_Inner.Position = value + NonceSize;
				m_Position = value;
			}
		}

		public override int Read(byte[] buffer, int offset, int count)
		{
			var read = m_Inner.Read(buffer, offset, count);
			m_KeyStream.Apply(buffer.AsSpan(offset, read), m_Position);
			m_Position += read;
			return read;
		}

		public override int Read(Span<byte> buffer)
		{
			var read = m_Inner.Read(buffer);
			m_KeyStream.Apply(buffer.Slice(0, read), m_Position);
			m_Position += read;
			return read;
		}

		public override long Seek(long offset, SeekOrigin origin)
		{
			var target = origin switch
			{
				SeekOrigin.Begin => offset,
				SeekOrigin.Current => Position + offset,
				SeekOrigin.End => Length + offset,
				_ => throw new ArgumentOutOfRangeException(nameof(origin)),
			};
			Position = target;
			return target;
		}

		public override void Flush()
		{
		}

		public override void SetLength(long value)
		{
			throw new NotSupportedException("The stream is read-only.");
		}

		public override void Write(byte[] buffer, int offset, int count)
		{
			throw new NotSupportedException("The stream is read-only.");
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing && !m_Disposed)
			{
				m_Disposed = true;
				m_KeyStream.Dispose();
				m_Inner.Dispose();
			}
			base.Dispose(disposing);
		}

		/// <summary>カウンタは前半 8 バイトが nonce、後半 8 バイトがブロック番号（ビッグエンディアン）。書く側と読む側で必ず揃える。</summary>
		sealed class KeyStream : IDisposable
		{
			readonly AesCtrKey m_Key;
			readonly int m_Bytes;
			ICryptoTransform m_Encryptor;
			byte[] m_Counters;
			byte[] m_Stream;

			long m_FirstBlock = -1;

			public KeyStream(AesCtrKey key, ReadOnlySpan<byte> nonce, int blocks)
			{
				m_Key = key;
				m_Bytes = BlockSize * blocks;
				m_Encryptor = key.Rent();
				m_Counters = ArrayPool<byte>.Shared.Rent(m_Bytes);
				m_Stream = ArrayPool<byte>.Shared.Rent(m_Bytes);
				for (var at = 0; at < m_Bytes; at += BlockSize)
				{
					nonce.CopyTo(m_Counters.AsSpan(at, NonceSize));
				}
			}

			public void Apply(Span<byte> data, long position)
			{
				while (data.Length > 0)
				{
					var block = position / BlockSize;
					if (m_FirstBlock < 0 || block < m_FirstBlock || (block - m_FirstBlock) * BlockSize >= m_Bytes)
					{
						Fill(block);
					}
					var start = (int)(position - m_FirstBlock * BlockSize);
					var length = Math.Min(data.Length, m_Bytes - start);
					Xor(data.Slice(0, length), m_Stream.AsSpan(start, length));
					data = data.Slice(length);
					position += length;
				}
			}

			void Fill(long firstBlock)
			{
				for (var at = 0; at < m_Bytes; at += BlockSize)
				{
					BinaryPrimitives.WriteInt64BigEndian(m_Counters.AsSpan(at + NonceSize, 8), firstBlock + at / BlockSize);
				}
				// ECB なので、並べたカウンタをまとめて暗号化しても、1 ブロックずつと同じ結果になる
				m_Encryptor.TransformBlock(m_Counters, 0, m_Bytes, m_Stream, 0);
				m_FirstBlock = firstBlock;
			}

			/// <summary>
			/// 渡される位置は 8 の倍数とは限らない。64bit の CPU は境界がそろっていなくても 8 バイトずつ読み書きできるが、
			/// 32bit の ARM は落ちうるので 1 バイトずつにする。MemoryMarshal.Read で 1 つずつ読む形は Mono で大きく遅くなるので使わない。
			/// </summary>
			static readonly bool s_Wide = IntPtr.Size == 8;

			static void Xor(Span<byte> data, ReadOnlySpan<byte> keyStream)
			{
				var i = 0;
				if (s_Wide)
				{
					var wide = MemoryMarshal.Cast<byte, ulong>(data);
					var keys = MemoryMarshal.Cast<byte, ulong>(keyStream);
					for (var j = 0; j < wide.Length; j++)
					{
						wide[j] ^= keys[j];
					}
					i = wide.Length * sizeof(ulong);
				}
				for (; i < data.Length; i++)
				{
					data[i] ^= keyStream[i];
				}
			}

			public void Dispose()
			{
				if (m_Encryptor == null)
				{
					return;
				}
				m_Key.Return(m_Encryptor);
				m_Encryptor = null;
				// 鍵の列は、共有のプールへ戻す前に消す
				ArrayPool<byte>.Shared.Return(m_Stream, true);
				ArrayPool<byte>.Shared.Return(m_Counters);
				m_Stream = null;
				m_Counters = null;
			}
		}
	}

	/// <summary>鍵を展開した AES の器を使い回す。器は同時に 1 つのストリームしか使えないので、使い終わったら戻す。</summary>
	internal sealed class AesCtrKey
	{
		readonly byte[] m_Key;
		readonly ConcurrentBag<ICryptoTransform> m_Pool = new ConcurrentBag<ICryptoTransform>();

		public AesCtrKey(byte[] key)
		{
			if (key == null) { throw new ArgumentNullException(nameof(key)); }
			// 長さの誤りは、初めて開くときではなく作った時点で知らせる
			if (key.Length != 16 && key.Length != 24 && key.Length != 32)
			{
				throw new ArgumentException($"The AES key must be 16, 24 or 32 bytes: {key.Length}", nameof(key));
			}
			m_Key = (byte[])key.Clone();
		}

		public ICryptoTransform Rent()
		{
			if (m_Pool.TryTake(out var encryptor))
			{
				return encryptor;
			}
			// 器が AES の本体を参照したまま使う実装（Mono）があるので、本体は破棄しない
			var aes = Aes.Create();
			aes.Key = m_Key;
			aes.Mode = CipherMode.ECB;
			// CTR はカウンタのブロックを暗号化して使うだけなので、詰め物は要らない
			aes.Padding = PaddingMode.None;
			return aes.CreateEncryptor();
		}

		public void Return(ICryptoTransform encryptor)
		{
			m_Pool.Add(encryptor);
		}
	}
}