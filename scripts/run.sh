#!/usr/bin/env bash
# Editor のコードをヘッドレスで1回実行する。
#
#   scripts/run.sh <名前空間.型.メソッド>
#   scripts/run.sh Assetchel.Testing.Editor.AssetchelFixture.Create
#
# 引数無しの public static メソッドを指す。アセットの生成や一括変換に使う。
#
# プロジェクトパスと Editor 版はこのスクリプトの位置から決まる。
# 引数でも環境変数でも変えられない。他プロジェクトを誤って操作しないため。
#
# batchmode / nographics / quit は unity run が付けるので、ここでは渡さない。
# 失敗は Unity の終了コードで判る。何が起きたかはログを読むこと。
set -euo pipefail

PROJECT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# 共通の検査。Editor の開閉を先に弾く
. "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
require_editor_closed "$PROJECT"
require_unity_free "$PROJECT"
VERSION="$(sed -n 's/^m_EditorVersion: //p' "$PROJECT/ProjectSettings/ProjectVersion.txt" | tr -d '\r')"

METHOD="${1:-}"
if [ -z "$METHOD" ]; then
	echo "実行するメソッドを指定してください。例: scripts/run.sh Namespace.Type.Method" >&2
	exit 2
fi

OUT="$PROJECT/Logs"
mkdir -p "$OUT"
LOG="$OUT/run.log"

unity run \
	--editor-version "$VERSION" \
	--timeout 900 \
	--no-banner --non-interactive \
	"$PROJECT" \
	-- \
	-executeMethod "$METHOD" \
	-logFile "$LOG"

echo "ログ: $LOG"
