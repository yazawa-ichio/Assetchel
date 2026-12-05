#!/usr/bin/env bash
# ラッパーが共通で使う検査。単体では実行しない。
#
# Unity は同じプロジェクトを2つのプロセスで開けない。バッチ実行のラッパーは
# Editor が閉じていることを、eval.sh は開いていることを要求する。
# 素の Unity のエラーは原因が読み取りにくいので、ここで先に弾く。

# Editor がこのプロジェクトを開いていないこと。開いていたら止める。
require_editor_closed() {
	local project="$1"
	local lock="$project/Temp/UnityLockfile"
	# Unity は開いている間このファイルを置く。正常に閉じれば消える
	if [ ! -e "$lock" ]; then
		return 0
	fi

	# ファイルの有無だけでは足りない。バッチ実行が異常終了すると残骸が残り、
	# Editor が動いていないのに止めてしまう。
	# Unity は開いている間このファイルを排他で握るので、書けるかどうかで見分ける。
	# 追記で 0 バイトを書くだけなので中身は変わらない。
	# 副シェルに包む。リダイレクトの失敗はシェル自身が出すので、
	# コマンド側の 2>/dev/null では消せない
	if ( : >> "$lock" ) 2>/dev/null; then
		echo "残っていたロックを無視します（Editor は動いていません）: $lock" >&2
		return 0
	fi

	echo "Editor がこのプロジェクトを開いています。バッチでは実行できません。" >&2
	echo "  Unity は同じプロジェクトを2つのプロセスで開けません。" >&2
	echo "  Editor を閉じてから実行してください。" >&2
	exit 4
}

# cygpath が要る。--project-path は Windows 形式のパスとの部分一致で照合するので、
# POSIX 形式のまま渡すと必ず 0 件になる。変換できないなら先に止める。
require_windows_path() {
	local project="$1"
	local converted
	if converted="$(cygpath -w "$project" 2>/dev/null)" && [ -n "$converted" ]; then
		printf '%s' "$converted"
		return 0
	fi
	echo "cygpath が見つからないため Windows 形式のパスを作れません。" >&2
	echo "  unity status の --project-path は Windows 形式との部分一致で照合します。" >&2
	echo "  POSIX 形式のまま渡すと必ず 0 件になり、開いていないと誤判定します。" >&2
	echo "  Git Bash か MSYS2 の環境で実行してください。" >&2
	exit 4
}

# 他のバッチ実行に塞がれていないこと。空くまで待つ。
#
# Unity CLI は「このプロジェクトは実行中のエディター（PID n）で既に開かれています」
# と言うが、**その PID が別プロジェクトのことがある。**
# -projectPath を相対で渡したバッチ実行があると、CLI はそれを自分の作業ディレクトリ
# 基準で解決するため、どのプロジェクトを指定しても開かれていると判定する。
#
#   Unity.exe -batchmode -quit -nographics -projectPath . -logFile <別リポジトリ>/...
#
# 素の失敗は原因が別プロジェクトにあると分からないので、ここで見分けて待つ。
require_unity_free() {
	local project="$1"
	local limit="${UNITY_BUSY_WAIT:-900}"
	local deadline=$(( $(date +%s) + limit ))
	local blocker announced=0
	while :; do
		blocker="$(unity_blocker "$project")"
		if [ -z "$blocker" ]; then
			if [ "$announced" -ne 0 ]; then
				echo "空きました。続けます。" >&2
			fi
			return 0
		fi
		if [ "$announced" -eq 0 ]; then
			echo "他のバッチ実行が Unity を握っています。空くまで待ちます（上限 ${limit} 秒）。" >&2
			echo "  $blocker" >&2
			announced=1
		fi
		if [ "$(date +%s)" -ge "$deadline" ]; then
			echo "${limit} 秒待っても空きませんでした。" >&2
			echo "  $blocker" >&2
			echo "  そのプロセスが終わるのを待つか、止めてから実行してください。" >&2
			echo "  待つ時間を変える: UNITY_BUSY_WAIT=1800 $0 ..." >&2
			exit 4
		fi
		sleep 3
	done
}

# パスを比べられる形に揃える。区切りは / に寄せ、大小は無視する。
# バックスラッシュを tr の置換先の末尾に置くと警告が出るので sed で潰す。
same_path() {
	printf '%s' "$1" | sed 's#\\#/#g' | tr 'A-Z' 'a-z'
}

# 塞いでいるプロセスを1つ返す。無ければ空。
# 見分けられない環境（PowerShell が無いなど）では空を返して素通りする。
unity_blocker() {
	local project="$1" project_win pid cmd path
	project_win="$(cygpath -w "$project" 2>/dev/null || printf '%s' "$project")"
	powershell.exe -NoProfile -Command \
		"Get-CimInstance Win32_Process -Filter \"Name='Unity.exe'\" | ForEach-Object { '{0}|{1}' -f \$_.ProcessId, \$_.CommandLine }" \
		2>/dev/null | tr -d '\r' | while IFS='|' read -r pid cmd; do
		# Editor 本体だけを見る。取り込みの子プロセスは -parentPid を持つ
		case "$cmd" in
		*-batch[Mm]ode*) ;;
		*) continue ;;
		esac
		case "$cmd" in
		*-parentPid*) continue ;;
		esac
		path="$(printf '%s' "$cmd" | sed -n 's/.*-projectPath[= ]*"\{0,1\}\([^" ]*\).*/\1/p')"
		# 区切りは見ない。case の括弧の中ではバックスラッシュが素通りせず、
		# [\\/] と書くと C:\... に一致しない。ドライブ文字と : だけで絶対と見る
		case "$path" in
		[A-Za-z]:?*)
			# 絶対指定。このプロジェクトを指しているときだけ塞ぐ
			if [ "$(same_path "$path")" = "$(same_path "$project_win")" ]; then
				echo "PID $pid がこのプロジェクトをバッチで開いています"
				break
			fi
			;;
		*)
			echo "PID $pid が -projectPath を相対で開いています（$path）。CLI がこのプロジェクトと取り違えます"
			break
			;;
		esac
	done
}

# Editor がこのプロジェクトを開いていて、繋がること。
require_editor_open() {
	local project_win="$1"
	local filtered filtered_status
	# 呼び出し側は set -e なので、代入の形で失敗させると次の行まで来ない。
	# if の条件にして終了コードを自分で拾う
	if filtered="$(unity status --project-path "$project_win" --format json --no-banner 2>&1)"; then
		filtered_status=0
	else
		filtered_status=$?
	fi
	if [ "$filtered_status" -eq 0 ] && printf '%s' "$filtered" | grep -q '"state": *"ready"'; then
		return 0
	fi

	# ここから先は原因の切り分け。絞り込みが 0 件でも unity status は
	# 「pipeline を入れろ」と言うので、それだけでは区別が付かない。
	# 引数なしの結果と突き合わせる。
	# 終了コードは CLI の版で変わる（0 件は 1.0 系で 6、1.3.0 で 12）ので見ず、
	# 返ってきた中身で判断する
	echo "このプロジェクトの Editor に繋がりません。" >&2
	echo "  渡した値: $project_win" >&2

	local all count
	all="$(unity status --format json --no-banner 2>&1)" || true
	count="$(printf '%s' "$all" | sed -n 's/.*"count": *\([0-9][0-9]*\).*/\1/p' | head -1)"

	if [ -z "$count" ]; then
		echo "  unity status 自体が失敗しました（終了コード $filtered_status）。" >&2
		printf '%s\n' "$all" | sed 's/^/    /' >&2
	elif [ "$count" -eq 0 ]; then
		echo "  Editor が1台も見えていません。" >&2
		echo "  開いていないか、com.unity.pipeline が入っていません。" >&2
	elif printf '%s' "$filtered" | grep -q '"state": *"unreachable"'; then
		# 見つかってはいるが要求が届かない。パイプライン 0.8 より前は 0.0.0.0 で
		# 待ち受けるので、別プロジェクトの Editor が 127.0.0.1 の同じ番号を
		# 持っていると要求が向こうへ行き 401 で弾かれる
		echo "  見えていますが要求が届きません（unreachable）。" >&2
		echo "  別プロジェクトの Editor と待ち受けの番号を取り合っている可能性があります。" >&2
		echo "  com.unity.pipeline が 0.8 より前なら、上げると解けます。" >&2
	elif ! printf '%s' "$filtered" | grep -q '"state"'; then
		echo "  他のプロジェクトの Editor は見えています（${count} 台）が、これは見えません。" >&2
		echo "  開いた直後は取り込みが終わるまで登録されません。少し待ってから試してください。" >&2
	else
		echo "  見えていますが ready ではありません。取り込みかコンパイルの途中です。" >&2
	fi
	echo "  一覧: unity status" >&2
	exit 4
}
