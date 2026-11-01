using UnityEngine;

namespace Assetchel.Logger
{
	/// <summary>
	/// Assetchel のログ。出力するメソッドは、シンボル（<c>ASSETCHEL_LOG_ALL</c> か <c>ASSETCHEL_LOG_&lt;段&gt;_OR_HIGHER</c>）が
	/// 未定義なら呼び出しごと消える。シンボルは Player Settings の Scripting Define Symbols に入れる。
	/// </summary>
	public static partial class Log
	{
		public static string Tag { get; set; } = "Assetchel";

		/// <summary>出力先。<c>null</c> にすると何も出なくなる。</summary>
		public static ILogOutput Handler { get; set; } = new UnityDebugLogOutput();

		/// <summary>これより詳しいものを落とす。</summary>
#if DEBUG
		public static LogLevel Level { get; set; } = LogLevel.Debug;
#else
		public static LogLevel Level { get; set; } = LogLevel.Warning;
#endif

		/// <summary>重い文字列を組み立てる前に確かめたいときに使う。</summary>
		public static bool IsEnabled(LogLevel level)
		{
			return level <= Level && Handler != null;
		}

		static void Write(LogLevel level, string message)
		{
			Handler?.Log(level, Tag, message);
		}

		static void Write(LogLevel level, Object context, string message)
		{
			Handler?.Log(context, level, Tag, message);
		}
	}
}