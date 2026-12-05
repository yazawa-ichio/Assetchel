#!/usr/bin/env bash
# 起動中の Editor で C# をその場で評価する。
#
#   scripts/eval.sh 'UnityEngine.Debug.Log(UnityEditor.EditorApplication.isPlaying);'
#   scripts/eval.sh -f snippet.cs
#   echo '...' | scripts/eval.sh -
#
# run.sh との違い:
#   run.sh   Editor を1回立ち上げて静的メソッドを実行する。開いていなくてよい
#   eval.sh  すでに開いている Editor に投げる。今のシーンの状態をそのまま触れる
#
# 前提: このプロジェクトに com.unity.pipeline が入っていて、Editor が開いていること。
#   unity pipeline install --project-path <このプロジェクト>
#
# 1回あたり 1 秒ほどかかる。**時間で変化するものの標本取りには使えない。**
# 数秒かけて動く値を追うなら、Unity 側に毎フレーム記録して後からまとめて読む。
#
# .cs を直した直後は refresh.sh を先に通す。取り込まれていない型は見えない。
#
# プロジェクトパスはこのスクリプトの位置から決まる。引数でも環境変数でも変えられない。
# Editor が複数開いていても、必ずこのプロジェクトのものに当たるようにするため。
set -euo pipefail

PROJECT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# 共通の検査。Editor の開閉を先に弾く
. "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
# --project-path は Windows 形式でないと一致しない
PROJECT_WIN="$(require_windows_path "$PROJECT")"
TIMEOUT="${UNITY_EVAL_TIMEOUT:-120}"

usage() {
	sed -n '2,18p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//' >&2
	exit 2
}

case "${1:-}" in
	'' | -h | --help) usage ;;
	-f)
		[ -n "${2:-}" ] || usage
		CODE="$(cat "$2")"
		;;
	-)
		CODE="$(cat)"
		;;
	*)
		CODE="$1"
		;;
esac

# まず投げる。事前に検査すると unity の起動が1回増え、1回あたりの所要時間が
# 4倍以上になる。連続して投げる場面ではそれが実行そのものを上回る。
# 失敗は速く返る（届かない指定で 0.2 秒ほど）ので、待たされることはない。
# パイプライン 0.9 からコマンドは「群 名前」で呼ぶ。旧名の eval は CLI が読み替えるが、
# 次のメジャー版で使えなくなる
STATUS=0
unity command script eval "$CODE" \
	--project-path "$PROJECT_WIN" \
	--timeout "$TIMEOUT" \
	--no-banner --non-interactive || STATUS=$?
if [ "$STATUS" -eq 0 ]; then
	exit 0
fi

# ここまで来たら失敗している。素の Unity のエラーは原因が読み取りにくいので、
# 繋がらないのが理由なら切り分けを出す。繋がっているなら投げたコードの問題
require_editor_open "$PROJECT_WIN"
exit "$STATUS"
