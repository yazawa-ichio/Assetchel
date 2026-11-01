#!/usr/bin/env bash
# .cs を .editorconfig の規則で整形する。
#
#   scripts/format.sh          変更のあるファイルだけ整形する
#   scripts/format.sh --all    所有単位ぜんぶを整形する
#   scripts/format.sh --check  検査のみ。ファイルを変更しない
#
# 既定を「変更のあるファイルだけ」にしているのは、単位ぜんぶを整形すると触っていない
# ファイルにも差分が出て、他ブランチやワークツリーと衝突するため。
#
# 対象は「所有単位」= 追跡された .editorconfig があるディレクトリの配下のみ。
# dotnet format は .editorconfig が無い場所でもインデントと末尾空白を組み込み既定で
# 整形してしまうため、--folder にプロジェクト全体を渡してはいけない。
set -euo pipefail

PROJECT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$PROJECT"

ALL=0
VERIFY=""
for arg in "$@"; do
	case "$arg" in
		--all) ALL=1 ;;
		--check) VERIFY="--verify-no-changes" ;;
		*)
			echo "不明な引数: $arg" >&2
			exit 2
			;;
	esac
done

editorconfigs="$(git ls-files --cached --others --exclude-standard | grep -E '(^|/)\.editorconfig$' || true)"
if [ -z "$editorconfigs" ]; then
	echo "所有単位がありません（.editorconfig が見つかりません）。"
	exit 0
fi
units="$(printf '%s\n' "$editorconfigs" | sed 's#\.editorconfig$##;s#/$##' | sort -u)"

if [ "$ALL" -eq 0 ]; then
	# git ls-files は cwd 相対だが git diff は既定でリポジトリルート相対。
	# --relative を付けないと基準がずれ、単位に一致せず黙って素通りする。
	changed="$(git diff --relative --name-only -- '*.cs'; git diff --cached --relative --name-only -- '*.cs'; git ls-files --others --exclude-standard -- '*.cs')"
	changed="$(printf '%s\n' "$changed" | grep -v '^$' | sort -u || true)"
	if [ -z "$changed" ]; then
		echo "変更のある .cs はありません。"
		exit 0
	fi
fi

status=0
for unit in $units; do
	[ -n "$unit" ] || unit="."

	if [ "$ALL" -eq 1 ]; then
		# shellcheck disable=SC2086
		dotnet format whitespace --folder "$unit" $VERIFY || status=$?
		continue
	fi

	if [ "$unit" = "." ]; then
		targets="$changed"
	else
		targets="$(printf '%s\n' "$changed" | grep "^$unit/" | sed "s#^$unit/##" || true)"
	fi
	[ -n "$targets" ] || continue

	# --include のパスは --folder からの相対。ベースがずれるとエラーも警告も出さず
	# 無処理のまま exit 0 で成功に見えるため、単位ごとに組み直す。
	# shellcheck disable=SC2086
	dotnet format whitespace --folder "$unit" --include $targets $VERIFY || status=$?
done

exit "$status"
