namespace Assetchel.Logger
{
	/// <summary>ログの粒度。値が大きいほど詳しい。</summary>
	public enum LogLevel
	{
		Off = -1,
		Error = 0,
		Warning = 1,
		Info = 2,
		Debug = 3,
		Trace = 4,
		All = Trace,
	}
}