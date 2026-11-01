using System.Text;

namespace Assetchel.Testing
{
	/// <summary>
	/// テストの暗号化。ビルド（暗号化）と実行時（復号）で同じ鍵を使う。
	/// </summary>
	/// <remarks>暗号化の経路を通すためだけのもの。配るものでは、鍵をコードに直に置かない。</remarks>
	public sealed class TestCrypto : AesCtrCrypto
	{
		public TestCrypto()
			: base(Encoding.ASCII.GetBytes("AssetchelTestKey0123456789abcdef"))
		{
		}
	}
}