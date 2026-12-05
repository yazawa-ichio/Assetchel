#!/usr/bin/env bash
# 変更を Editor へ取り込み、コンパイルが終わるまで待つ。通ったかどうかも返す。
#
#   scripts/refresh.sh
#   scripts/refresh.sh 300      # 待つ上限（秒）。既定 180
#
# Editor がフォーカスを持たない間は、スクリプトを直しても自動では取り込まれない。
# 外から操作するときは eval.sh の前にこれを通す。そうしないと、直したはずの型が
# 見えないまま eval.sh が「そんな型は無い」と言う。
#
# パイプラインの script recompile を使う。フォーカスが無くても動き、新しく足した
# ファイルも拾う。自動取り込みの設定には頼らない。
#
# 終了コード:
#   0  コンパイルが通った（直すものが無かった場合も含む）
#   6  コンパイルが通らなかった。エラーを標準エラーへ出す
#   4  上限まで待っても終わらなかった / Editor に繋がらない
#
# プロジェクトパスはこのスクリプトの位置から決まる。引数でも環境変数でも変えられない。
set -euo pipefail

PROJECT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# 共通の検査。Editor の開閉を先に弾く
. "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
PROJECT_WIN="$(require_windows_path "$PROJECT")"
require_editor_open "$PROJECT_WIN"

LIMIT="${1:-180}"
case "$LIMIT" in
'' | *[!0-9]*)
	echo "待つ秒数は数字で指定してください: $LIMIT" >&2
	exit 2
	;;
esac

# コンパイル中やドメインの再読み込み中は繋がらないことがある。
# 待っている間の失敗は異常ではないので、終了コードは見ずに中身で判断する
send() {
	unity command "$@" \
		--project-path "$PROJECT_WIN" \
		--timeout 20 \
		--format json --no-banner --non-interactive 2>/dev/null || true
}

# {"status":"compiling", ...} から1つの欄を取り出す
field() {
	sed -n "s/.*\"$1\": *\"\{0,1\}\([A-Za-z_]*\)\"\{0,1\}.*/\1/p" | head -1
}

fail() {
	echo "コンパイルが通りませんでした。" >&2
	# errors は配列のまま出す。形を決め打ちして崩すより、そのまま見せる
	printf '%s\n' "$1" | sed -n 's/.*"errors": *\(\[.*\]\).*/  \1/p' >&2
	echo "  詳しくは Editor の Console か Logs/Editor.log" >&2
	exit 6
}

START="$(send script recompile)"
case "$(printf '%s' "$START" | field status)" in
failed)
	# 直すものは無いが、既にコンパイルが通っていない
	fail "$(send script recompile_status)"
	;;
'')
	echo "script recompile に返事がありません。" >&2
	exit 4
	;;
esac
echo "取り込みとコンパイルを要求しました。終わるまで待ちます（上限 ${LIMIT} 秒）"

DEADLINE=$(( $(date +%s) + LIMIT ))
while [ "$(date +%s)" -lt "$DEADLINE" ]; do
	RESULT="$(send script recompile_status)"
	case "$(printf '%s' "$RESULT" | field status)" in
	completed | up_to_date)
		# 終わったことと通ったことは別。結果の欄を見る
		if [ "$(printf '%s' "$RESULT" | field failed)" = "true" ] \
			|| [ "$(printf '%s' "$RESULT" | field compilationFailed)" = "true" ]; then
			fail "$RESULT"
		fi
		echo "終わりました"
		exit 0
		;;
	esac
	sleep 2
done

echo "${LIMIT} 秒待っても終わりませんでした。" >&2
echo "  Editor の画面を見て、進んでいるか・ダイアログで止まっていないかを確かめてください。" >&2
echo "  待つ時間を延ばす: scripts/refresh.sh 600" >&2
exit 4
