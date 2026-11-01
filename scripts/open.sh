#!/usr/bin/env bash
# このプロジェクトを Editor で開く。
#
#   scripts/open.sh
#
# すでに開いていれば何もしない。開いた後は scripts/eval.sh で操作できる。
#
# プロジェクトパスと Editor 版はこのスクリプトの位置から決まる。
# 引数でも環境変数でも変えられない。他プロジェクトを誤って開かないため。
set -euo pipefail

PROJECT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
VERSION="$(sed -n 's/^m_EditorVersion: //p' "$PROJECT/ProjectSettings/ProjectVersion.txt" | tr -d '\r')"

# 取り込み中で繋がらないだけの場合もあるので、Unity のロックで見る
if [ -e "$PROJECT/Temp/UnityLockfile" ]; then
	echo "すでに開いています。"
	exit 0
fi

unity open "$PROJECT" --editor-version "$VERSION" --no-banner --non-interactive
echo "開きました。繋がるまで少しかかります: unity pipeline list"
