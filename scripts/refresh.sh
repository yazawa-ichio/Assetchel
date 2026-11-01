#!/usr/bin/env bash
# 変更を Editor へ取り込み、コンパイルが終わるまで待つ。
#
#   scripts/refresh.sh
#   scripts/refresh.sh 300      # 待つ上限（秒）。既定 180
#
# Editor がフォーカスを持たない間は、スクリプトを直しても自動では取り込まれない。
# 外から操作するときは eval.sh の前にこれを通す。そうしないと、直したはずの型が
# 見えないまま eval.sh が「そんな型は無い」と言う。
#
# 自動取り込みの設定には頼らず、取り込みとコンパイルを明示的に要求する。
#
# **通ったかどうかは見ない。** 待つのは「動きが止まるまで」で、コンパイルが
# 失敗していれば次の eval.sh や run.sh がそこで落ちる。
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
# 待っている間の失敗は異常ではないので、短い timeout で諦めて次の周回へ回す
send() {
	unity command eval "$1" \
		--project-path "$PROJECT_WIN" \
		--timeout 20 \
		--no-banner --non-interactive --format json 2>/dev/null || true
}

send 'UnityEditor.AssetDatabase.Refresh(UnityEditor.ImportAssetOptions.ForceUpdate);
UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilation();' >/dev/null
echo "取り込みとコンパイルを要求しました。終わるまで待ちます（上限 ${LIMIT} 秒）"

DEADLINE=$(( $(date +%s) + LIMIT ))
IDLE=0
while [ "$(date +%s)" -lt "$DEADLINE" ]; do
	STATE="$(send 'return UnityEditor.EditorApplication.isCompiling
	|| UnityEditor.EditorApplication.isUpdating ? "busy" : "idle";' \
		| sed -n 's/.*"result": *"\([a-z]*\)".*/\1/p' | head -1)"
	if [ "$STATE" = "idle" ]; then
		IDLE=$((IDLE + 1))
	else
		IDLE=0
	fi
	# 2回続けて idle なら落ち着いたと見なす。要求した直後はまだ動き出して
	# いないことがあり、1回だけの idle では取りこぼす
	if [ "$IDLE" -ge 2 ]; then
		echo "終わりました"
		exit 0
	fi
	sleep 2
done

echo "${LIMIT} 秒待っても終わりませんでした。" >&2
echo "  Editor がコンパイルを始めていない可能性があります。" >&2
echo "  Editor の画面を見て、進んでいるか・エラーで止まっていないかを確かめてください。" >&2
echo "  待つ時間を延ばす: scripts/refresh.sh 600" >&2
exit 4
