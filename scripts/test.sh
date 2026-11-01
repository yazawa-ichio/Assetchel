#!/usr/bin/env bash
# Unity テストのヘッドレス実行。
#
#   scripts/test.sh                          EditMode 全件
#   scripts/test.sh playmode                 PlayMode 全件
#   scripts/test.sh playmode Retry           テスト名で絞る（部分一致）
#   scripts/test.sh editmode Assetchel.Tests 名前空間・アセンブリで絞る
#   scripts/test.sh player                   PlayMode を Windows の Player（IL2CPP）に焼いて流す
#   scripts/test.sh player Retry             同上。テスト名で絞る
#
# プロジェクトパスと Editor 版はこのスクリプトの位置から決まる。
# 引数でも環境変数でも変えられない。他プロジェクトを誤って操作しないため。
set -euo pipefail

PROJECT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# 共通の検査。Editor の開閉を先に弾く
. "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
require_editor_closed "$PROJECT"
require_unity_free "$PROJECT"
VERSION="$(sed -n 's/^m_EditorVersion: //p' "$PROJECT/ProjectSettings/ProjectVersion.txt" | tr -d '\r')"

MODE="EditMode"
case "${1:-}" in
	editmode | EditMode) shift ;;
	playmode | PlayMode)
		MODE="PlayMode"
		shift
		;;
	player | Player)
		MODE="Player"
		shift
		;;
esac
FILTER="${1:-}"

OUT="$PROJECT/TestResults"
mkdir -p "$OUT"

if [ "$MODE" = "Player" ]; then
	# unity test は Player を選べず、unity run は -quit を付けて Player の結果を待たずに終わるので、
	# Unity.exe を直に起動して Test Framework の起動引数で流す
	installed="$(unity editors path "$VERSION" --no-banner | tr -d '\r' || true)"
	if [ -z "$installed" ]; then
		echo "Editor $VERSION が見つかりません。" >&2
		exit 1
	fi
	EDITOR="$(cygpath -u "$installed")/Editor/Unity.exe"
	if [ ! -x "$EDITOR" ]; then
		echo "Editor が見つかりません: $EDITOR" >&2
		exit 1
	fi
	RESULT="$OUT/Player.xml"
	SETTINGS="$OUT/PlayerSettings.json"
	LOG="$OUT/Player.log"
	rm -f "$RESULT"
	echo '{ "scriptingBackend": "IL2CPP" }' > "$SETTINGS"
	set -- \
		-batchmode \
		-projectPath "$(cygpath -w "$PROJECT")" \
		-runTests \
		-testPlatform StandaloneWindows64 \
		-testSettingsFile "$(cygpath -w "$SETTINGS")" \
		-testResults "$(cygpath -w "$RESULT")" \
		-logFile "$(cygpath -w "$LOG")"
	if [ -n "$FILTER" ]; then
		set -- "$@" -testFilter "$FILTER"
	fi
	status=0
	timeout 3600 "$EDITOR" "$@" || status=$?
	echo "ログ: $LOG"
	if [ ! -f "$RESULT" ]; then
		echo "結果が書かれていません（終了コード $status）。ログを確かめてください。" >&2
		exit 1
	fi
	summary="$(grep -o '<test-run [^>]*>' "$RESULT" | head -1 || true)"
	count() {
		sed -n "s/.* $1=\"\([0-9]*\)\".*/\1/p" <<< "$summary"
	}
	total="$(count total)"
	passed="$(count passed)"
	failed="$(count failed)"
	inconclusive="$(count inconclusive)"
	skipped="$(count skipped)"
	echo "結果: $RESULT（$total 件、成功 $passed 件、失敗 $failed 件、結論なし $inconclusive 件、スキップ $skipped 件）"
	# 0 件の成功は、Player で何も流れていないことを隠すので失敗にする
	if [ "${total:-0}" -eq 0 ]; then
		echo "テストが 1 件も実行されていません。" >&2
		exit 1
	fi
	# 前提が崩れて結論の出ないものは失敗に数えられないので、全件の成功を求める
	if [ "$status" -ne 0 ] || [ "${passed:-0}" -ne "$total" ]; then
		exit 1
	fi
	exit 0
fi

set -- \
	--editor-version "$VERSION" \
	--mode "$MODE" \
	--report-format junit \
	--output "$OUT/$MODE.xml" \
	--timeout 1800 \
	--no-banner --non-interactive
if [ -n "$FILTER" ]; then
	set -- "$@" --filter "$FILTER"
fi

unity test "$PROJECT" "$@"
