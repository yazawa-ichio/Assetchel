using Assetchel.Logger;
using NUnit.Framework;

namespace Assetchel.Tests
{
	/// <summary>
	/// Assetchel のログを止める。失敗をわざと起こすテストで、Error のログがテストを失敗にしないように。
	/// </summary>
	[SetUpFixture]
	public sealed class LogSetup
	{
		LogLevel m_Level;

		[OneTimeSetUp]
		public void SetUp()
		{
			m_Level = Log.Level;
			Log.Level = LogLevel.Off;
		}

		[OneTimeTearDown]
		public void TearDown()
		{
			Log.Level = m_Level;
		}
	}
}