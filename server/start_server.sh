#!/bin/sh
# Start the SpireAdvisor (v1.7.4 / STS2 v0.114.0) local TCP inference server on macOS (Apple Silicon / Intel) or Linux.
# Creates ~/.spireadvisor/venv (Python 3.10-3.13, or auto-downloads portable Python 3.11)
# and installs torch + numpy on first run.
set -eu

SERVER_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
REPO_DIR=$(CDPATH= cd -- "$SERVER_DIR/.." && pwd)
SERVER_PY="$SERVER_DIR/advisor_server.py"
REQ_TXT="$SERVER_DIR/requirements.txt"
BASE_DIR="${SPIREADVISOR_HOME:-$HOME/.spireadvisor}"
VENV_DIR="${SPIREADVISOR_VENV:-$BASE_DIR/venv}"

CKPT="${SPIREADVISOR_CKPT:-}"
MODEL="${SPIREADVISOR_MODEL:-auto}"
MODELS_DIR="${SPIREADVISOR_MODELS_DIR:-$REPO_DIR/models}"
EXTRA_MODELS_DIRS=""
VOCAB_DIR="${SPIREADVISOR_VOCAB_DIR:-$REPO_DIR/vocab}"
PORT="${SPIREADVISOR_PORT:-47800}"
DEVICE="${SPIREADVISOR_DEVICE:-auto}"
WEIGHTS="${SPIREADVISOR_WEIGHTS:-ema}"
BIND="${SPIREADVISOR_BIND:-127.0.0.1}"
RULES_MODE="${SPIREADVISOR_RULES_MODE:-ckpt}"
NO_UX_GUARD="${SPIREADVISOR_NO_UX_GUARD:-0}"
NO_AUTO_SWITCH="${SPIREADVISOR_NO_AUTO_SWITCH:-0}"
PARENT_PID="${SPIREADVISOR_PARENT_PID:-0}"
LOG_FILE="${SPIREADVISOR_LOG:-}"
EXPLICIT_PYTHON="${PYTHON3:-${SPIREADVISOR_PYTHON:-}}"

while [ $# -gt 0 ]; do
    case "$1" in
        --ckpt)           CKPT="$2"; shift 2 ;;
        --model)          MODEL="$2"; shift 2 ;;
        --models-dir)     MODELS_DIR="$2"; shift 2 ;;
        --extra-models-dir)
            if [ -n "$EXTRA_MODELS_DIRS" ]; then
                EXTRA_MODELS_DIRS="${EXTRA_MODELS_DIRS}:$2"
            else
                EXTRA_MODELS_DIRS="$2"
            fi
            shift 2 ;;
        --vocab-dir)      VOCAB_DIR="$2"; shift 2 ;;
        --port)           PORT="$2"; shift 2 ;;
        --device)         DEVICE="$2"; shift 2 ;;
        --weights)        WEIGHTS="$2"; shift 2 ;;
        --bind|--host)    BIND="$2"; shift 2 ;;
        --rules-mode)     RULES_MODE="$2"; shift 2 ;;
        --no-ux-guard)    NO_UX_GUARD=1; shift 1 ;;
        --no-auto-switch) NO_AUTO_SWITCH=1; shift 1 ;;
        --parent-pid)     PARENT_PID="$2"; shift 2 ;;
        --log)            LOG_FILE="$2"; shift 2 ;;
        --python)         EXPLICIT_PYTHON="$2"; shift 2 ;;
        -h|--help)
            echo "Usage: $0 [--ckpt PATH] [--model auto|silent|defect|ironclad|fool|regent|necrobinder] [--models-dir DIR] [--vocab-dir DIR] [--port 47800] [--device auto|cpu|mps|cuda] [--weights ema|online] [--bind 127.0.0.1] [--rules-mode ckpt|free|mask|teach] [--no-ux-guard] [--no-auto-switch] [--parent-pid PID] [--log FILE] [--python PATH]"
            exit 0
            ;;
        *)
            echo "Unknown option: $1" >&2
            exit 2
            ;;
    esac
done

if [ -n "$CKPT" ] && [ ! -f "$CKPT" ]; then
    echo "[SA_STAGE] NO_MODELS"
    echo "Error: checkpoint not found: $CKPT" >&2
    exit 2
fi
if [ -z "$CKPT" ]; then
    HAS_PT=0
    for cand in "$MODELS_DIR"/*.pt; do
        if [ -f "$cand" ]; then
            HAS_PT=1
            break
        fi
    done
    if [ "$HAS_PT" = "0" ] && [ -n "$EXTRA_MODELS_DIRS" ]; then
        OLD_IFS="$IFS"
        IFS=':'
        for emd in $EXTRA_MODELS_DIRS; do
            for cand in "$emd"/*.pt; do
                if [ -f "$cand" ]; then
                    HAS_PT=1
                    break
                fi
            done
            [ "$HAS_PT" = "1" ] && break
        done
        IFS="$OLD_IFS"
    fi
    if [ "$HAS_PT" = "0" ]; then
        echo "[SA_STAGE] NO_MODELS"
        echo "[提示] 未在 $MODELS_DIR 目录中找到 .pt 模型权重文件。" >&2
        echo "请从 https://github.com/YuuLuo/spirenet/releases 下载 .pt 权重并放入 models/ 目录（支持全 6 角色自动切换，同一角色只放一个文件）。" >&2
        echo "Error: no .pt checkpoint found in $MODELS_DIR. Place .pt file(s) in models/ or pass --ckpt <path>." >&2
        exit 2
    fi
fi

# ---- Process-safe bootstrap lockfile (mkdir-based with stale-PID cleanup) ----
LOCK_DIR="$BASE_DIR/.bootstrap.lock"
LOCK_HELD=0

release_bootstrap_lock() {
    if [ "$LOCK_HELD" = "1" ]; then
        rm -rf -- "$LOCK_DIR" 2>/dev/null || true
        LOCK_HELD=0
    fi
}

acquire_bootstrap_lock() {
    mkdir -p "$BASE_DIR"
    WAIT_SEC=0
    LOGGED_WAIT=0
    while ! mkdir "$LOCK_DIR" 2>/dev/null; do
        if [ -f "$LOCK_DIR/pid" ]; then
            OLD_PID=$(cat "$LOCK_DIR/pid" 2>/dev/null || true)
            case "$OLD_PID" in
                ''|*[!0-9]*) ;;
                *)
                    if ! kill -0 "$OLD_PID" 2>/dev/null; then
                        echo "Removing stale bootstrap lock from dead PID $OLD_PID..." >&2
                        rm -rf -- "$LOCK_DIR" 2>/dev/null || true
                        continue
                    fi
                    ;;
            esac
        elif [ "$WAIT_SEC" -ge 5 ]; then
            rm -rf -- "$LOCK_DIR" 2>/dev/null || true
            continue
        fi
        if [ "$WAIT_SEC" -ge 180 ]; then
            echo "Warning: timed out waiting for bootstrap lock ($LOCK_DIR); continuing." >&2
            return 0
        fi
        if [ "$LOGGED_WAIT" = "0" ]; then
            echo "Another SpireAdvisor instance is bootstrapping Python; waiting..." >&2
            LOGGED_WAIT=1
        fi
        sleep 1
        WAIT_SEC=$((WAIT_SEC + 1))
    done
    printf '%s\n' "$$" > "$LOCK_DIR/pid"
    LOCK_HELD=1
}

trap release_bootstrap_lock EXIT INT TERM HUP

is_macos_stub() {
    [ "$(uname -s)" = "Darwin" ] || return 1
    [ "$1" = "/usr/bin/python3" ] || return 1
    xcode-select -p >/dev/null 2>&1 && return 1
    return 0
}

python_supports_venv() {
    cand="$1"
    [ -n "$cand" ] || return 1
    resolved=$(command -v "$cand" 2>/dev/null || true)
    [ -n "$resolved" ] || return 1
    if is_macos_stub "$resolved"; then
        return 1
    fi
    if "$resolved" -c 'import sys, venv, ssl; v = sys.version_info[:2]; sys.exit(0 if (3, 10) <= v <= (3, 13) else 1)' >/dev/null 2>&1; then
        printf '%s\n' "$resolved"
        return 0
    fi
    return 1
}

venv_healthy() {
    [ -x "$VENV_DIR/bin/python" ] && "$VENV_DIR/bin/python" -c 'import sys, ssl, pip; sys.exit(0 if sys.version_info >= (3, 10) else 1)' >/dev/null 2>&1
}

venv_has_deps() {
    [ -x "$VENV_DIR/bin/python" ] && "$VENV_DIR/bin/python" -c 'import sys, torch, numpy; sys.exit(0 if sys.version_info >= (3, 10) else 1)' >/dev/null 2>&1
}

find_python3() {
    if [ -n "$EXPLICIT_PYTHON" ]; then
        resolved=$(command -v "$EXPLICIT_PYTHON" 2>/dev/null || true)
        if [ -n "$resolved" ] && ! is_macos_stub "$resolved" \
            && "$resolved" -c 'import sys, venv, ssl; sys.exit(0 if sys.version_info >= (3, 10) else 1)' >/dev/null 2>&1; then
            printf '%s\n' "$resolved"
            return 0
        fi
        return 1
    fi
    if [ "${SPIREADVISOR_FORCE_PORTABLE_PYTHON:-0}" = "1" ]; then
        return 1
    fi
    for cand in "$BASE_DIR/python/bin/python3" python3.11 python3.12 python3.10 python3.13 python3 /opt/homebrew/bin/python3 /usr/local/bin/python3; do
        if found=$(python_supports_venv "$cand"); then
            printf '%s\n' "$found"
            return 0
        fi
    done
    return 1
}

verify_file_sha256() {
    TARGET_FILE="$1"
    WANT_SHA="$2"
    [ -f "$TARGET_FILE" ] || return 1
    [ -n "$WANT_SHA" ] || return 1
    GOT_SHA=""
    if command -v sha256sum >/dev/null 2>&1; then
        GOT_SHA=$(sha256sum "$TARGET_FILE" | awk '{print $1}')
    elif command -v shasum >/dev/null 2>&1; then
        GOT_SHA=$(shasum -a 256 "$TARGET_FILE" | awk '{print $1}')
    elif command -v openssl >/dev/null 2>&1; then
        GOT_SHA=$(openssl dgst -sha256 "$TARGET_FILE" | awk '{print $NF}')
    else
        echo "Error: no SHA-256 verification tool (sha256sum/shasum/openssl) found." >&2
        return 1
    fi
    GOT_SHA=$(printf '%s' "$GOT_SHA" | tr 'A-F' 'a-f')
    WANT_SHA=$(printf '%s' "$WANT_SHA" | tr 'A-F' 'a-f')
    [ "$GOT_SHA" = "$WANT_SHA" ]
}

install_portable_python() {
    PORTABLE_PY="$BASE_DIR/python/bin/python3"
    if [ -x "$PORTABLE_PY" ] && "$PORTABLE_PY" -c 'import sys, venv, ssl; sys.exit(0 if sys.version_info >= (3, 10) else 1)' >/dev/null 2>&1; then
        printf '%s\n' "$PORTABLE_PY"
        return 0
    fi
    OS_NAME=$(uname -s)
    ARCH_NAME=$(uname -m)
    TRIPLE=""
    EXPECTED_SHA256=""
    # Official astral-sh/python-build-standalone 20261124 SHA256SUMS for cpython-3.11.18+20261124-*-install_only_stripped.tar.gz
    case "${OS_NAME}:${ARCH_NAME}" in
        Darwin:arm64|Darwin:aarch64)
            TRIPLE="aarch64-apple-darwin"
            EXPECTED_SHA256="e9840948169972436f80241773458cdb95923a639f652c01bdc3f1066e45f113"
            ;;
        Darwin:x86_64)
            TRIPLE="x86_64-apple-darwin"
            EXPECTED_SHA256="3dd4e8c5fb66e8fa9bfcf5cb79d1c199d95aa04e93f9eedcc341e9622812165f"
            ;;
        Linux:x86_64)
            TRIPLE="x86_64-unknown-linux-gnu"
            EXPECTED_SHA256="d873f435e58d396a18858d4f52a335f1abe8cea385cb9d411ec511f958249d54"
            ;;
        Linux:aarch64|Linux:arm64)
            TRIPLE="aarch64-unknown-linux-gnu"
            EXPECTED_SHA256="564634e82b57d0b7bb98172594614a693a716bf2c5b33a66a2716c19ffb0233e"
            ;;
        *) return 1 ;;
    esac

    echo "[SA_STAGE] INSTALLING_PYTHON" >&2
    echo "No Python 3.10-3.13 found; downloading portable Python 3.11 ($TRIPLE)..." >&2
    mkdir -p "$BASE_DIR"
    TAG="20261124"
    FNAME_RAW="cpython-3.11.18+${TAG}-${TRIPLE}-install_only_stripped.tar.gz"
    FNAME_ESC="cpython-3.11.18%2B${TAG}-${TRIPLE}-install_only_stripped.tar.gz"
    TMP_ARC="$BASE_DIR/_portable_python.tar.gz"
    TMP_EXT="$BASE_DIR/_portable_extract"
    rm -rf -- "$TMP_ARC" "$TMP_EXT"

    DL_OK=0
    for URL in \
        "https://registry.npmmirror.com/-/binary/python-build-standalone/${TAG}/${FNAME_RAW}" \
        "https://github.com/astral-sh/python-build-standalone/releases/download/${TAG}/${FNAME_ESC}"
    do
        GOT_ARC=0
        if command -v curl >/dev/null 2>&1; then
            if curl -fsSL --connect-timeout 10 --speed-limit 65536 --speed-time 10 --max-time 180 -o "$TMP_ARC" "$URL" >&2; then
                GOT_ARC=1
            fi
        elif command -v wget >/dev/null 2>&1; then
            if wget -q -O "$TMP_ARC" "$URL" >&2; then
                GOT_ARC=1
            fi
        fi
        if [ "$GOT_ARC" = "1" ]; then
            if verify_file_sha256 "$TMP_ARC" "$EXPECTED_SHA256"; then
                DL_OK=1
                break
            fi
            echo "Warning: SHA-256 mismatch for $URL; deleting and trying next mirror..." >&2
        fi
        rm -f -- "$TMP_ARC"
    done
    [ "$DL_OK" = "1" ] || return 1

    mkdir -p "$TMP_EXT"
    tar -xzf "$TMP_ARC" -C "$TMP_EXT" >&2 || { rm -rf -- "$TMP_ARC" "$TMP_EXT"; return 1; }
    rm -f -- "$TMP_ARC"
    if [ ! -x "$TMP_EXT/python/bin/python3" ]; then
        rm -rf -- "$TMP_EXT"
        return 1
    fi
    rm -rf -- "$BASE_DIR/python"
    mv "$TMP_EXT/python" "$BASE_DIR/python"
    rm -rf -- "$TMP_EXT"
    printf '%s\n' "$PORTABLE_PY"
    return 0
}

write_default_mirrors() {
    MODE="$1"
    OUT_FILE="$2"
    : > "$OUT_FILE"
    if [ "$MODE" = "pytorch-cpu" ]; then
        if [ -n "${SPIREADVISOR_TORCH_INDEX:-}" ]; then
            printf '自定义镜像|%s|-|-1|-|-|-\n' "$SPIREADVISOR_TORCH_INDEX" >> "$OUT_FILE"
        fi
        cat >> "$OUT_FILE" <<'EOF'
清华 PyTorch CPU 镜像|https://mirrors.tuna.tsinghua.edu.cn/pytorch/whl/cpu/|mirrors.tuna.tsinghua.edu.cn|-1|-|-|-
南大 PyTorch CPU 镜像|https://mirrors.nju.edu.cn/pytorch/whl/cpu/|mirrors.nju.edu.cn|-1|-|-|-
交大 PyTorch CPU 镜像|https://mirror.sjtu.edu.cn/pytorch-wheels/cpu/|mirror.sjtu.edu.cn|-1|-|-|-
官方 PyTorch CPU 源|https://download.pytorch.org/whl/cpu/|download.pytorch.org|-1|-|-|-
EOF
    else
        if [ -n "${SPIREADVISOR_PIP_INDEX:-}" ]; then
            printf '自定义镜像|%s|-|-1|-|-|-\n' "$SPIREADVISOR_PIP_INDEX" >> "$OUT_FILE"
        fi
        cat >> "$OUT_FILE" <<'EOF'
阿里云镜像|https://mirrors.aliyun.com/pypi/simple/|mirrors.aliyun.com|-1|-|-|-
腾讯云镜像|https://mirrors.cloud.tencent.com/pypi/simple/|mirrors.cloud.tencent.com|-1|-|-|-
清华镜像|https://pypi.tuna.tsinghua.edu.cn/simple/|pypi.tuna.tsinghua.edu.cn|-1|-|-|-
华为云镜像|https://repo.huaweicloud.com/repository/pypi/simple/|repo.huaweicloud.com|-1|-|-|-
中科大镜像|https://pypi.mirrors.ustc.edu.cn/simple/|pypi.mirrors.ustc.edu.cn|-1|-|-|-
官方 PyPI|https://pypi.org/simple/|pypi.org|-1|-|-|-
EOF
    fi
}

probe_mirrors_to_file() {
    MODE="$1"
    OUT_FILE="$2"
    NO_WHEEL_FLAG="${3:-}"
    MIRROR_PROBE="$SERVER_DIR/mirror_probe.py"
    rm -f -- "$OUT_FILE"
    if [ -f "$MIRROR_PROBE" ]; then
        if [ -n "$NO_WHEEL_FLAG" ]; then
            "$VENV_DIR/bin/python" -X utf8 -u "$MIRROR_PROBE" probe --mode "$MODE" --no-wheel --out "$OUT_FILE" >/dev/null 2>&1 || true
        else
            "$VENV_DIR/bin/python" -X utf8 -u "$MIRROR_PROBE" probe --mode "$MODE" --out "$OUT_FILE" >/dev/null 2>&1 || true
        fi
    fi
    if [ ! -s "$OUT_FILE" ]; then
        write_default_mirrors "$MODE" "$OUT_FILE"
    fi
}

pip_install_with_index() {
    EXTRA_PIP_ARGS="$1"
    M_IDX="$2"
    M_HOST="$3"
    LOCAL_WHL="$4"
    OTHER_REQ="$5"

    if [ -n "$LOCAL_WHL" ] && [ -f "$LOCAL_WHL" ]; then
        if [ -s "$OTHER_REQ" ]; then
            # shellcheck disable=SC2086
            "$VENV_DIR/bin/python" -X utf8 -u -m pip install --isolated --prefer-binary --no-warn-script-location --timeout 30 --retries 2 $EXTRA_PIP_ARGS \
                -i "$M_IDX" "$LOCAL_WHL" -r "$OTHER_REQ"
        else
            # shellcheck disable=SC2086
            "$VENV_DIR/bin/python" -X utf8 -u -m pip install --isolated --prefer-binary --no-warn-script-location --timeout 30 --retries 2 $EXTRA_PIP_ARGS \
                -i "$M_IDX" "$LOCAL_WHL"
        fi
        return $?
    fi

    # shellcheck disable=SC2086
    "$VENV_DIR/bin/python" -X utf8 -u -m pip install --isolated --prefer-binary --no-warn-script-location --timeout 30 --retries 2 $EXTRA_PIP_ARGS \
        -i "$M_IDX" -r "$REQ_TXT"
    return $?
}

run_pip_install_with_mirrors() {
    EXTRA_PIP_ARGS="$1"
    WHEEL_DIR="$2"
    MIRROR_PROBE="$SERVER_DIR/mirror_probe.py"
    PYPI_LIST="$WHEEL_DIR/_pypi_mirrors.txt"
    TORCH_LIST="$WHEEL_DIR/_torch_mirrors.txt"
    OTHER_REQ="$WHEEL_DIR/_req_other.txt"

    # On Linux without NVIDIA GPU, use CPU-only PyTorch index (~180 MB vs ~2.5 GB CUDA wheel).
    LINUX_CPU=0
    if [ "$(uname -s)" = "Linux" ] && ! command -v nvidia-smi >/dev/null 2>&1; then
        LINUX_CPU=1
    fi

    TORCH_OK=0
    if [ -z "$EXTRA_PIP_ARGS" ] && "$VENV_DIR/bin/python" -X utf8 -c 'import torch' >/dev/null 2>&1; then
        TORCH_OK=1
    fi

    echo "[SA_PROGRESS] 正在测速选择最快镜像源…"
    if [ "$LINUX_CPU" = "1" ]; then
        probe_mirrors_to_file "pypi" "$PYPI_LIST" "--no-wheel"
        if [ "$TORCH_OK" = "0" ]; then
            probe_mirrors_to_file "pytorch-cpu" "$TORCH_LIST" ""
        else
            probe_mirrors_to_file "pytorch-cpu" "$TORCH_LIST" "--no-wheel"
        fi
    else
        if [ "$TORCH_OK" = "0" ]; then
            probe_mirrors_to_file "pypi" "$PYPI_LIST" ""
        else
            probe_mirrors_to_file "pypi" "$PYPI_LIST" "--no-wheel"
        fi
        cp "$PYPI_LIST" "$TORCH_LIST"
    fi

    # Build non-torch requirements list so pip never raises Double-Requirement when installing local torch .whl.
    "$VENV_DIR/bin/python" -X utf8 -c '
import re, sys
src, dst = sys.argv[1], sys.argv[2]
kept = []
with open(src, "r", encoding="utf-8") as f:
    for line in f:
        s = line.strip()
        if not s or s.startswith("#"):
            continue
        if re.match(r"^torch($|[\s\[<>=!~;])", s, re.I):
            continue
        kept.append(s)
with open(dst, "w", encoding="utf-8") as out:
    if kept:
        out.write("\n".join(kept) + "\n")
' "$REQ_TXT" "$OTHER_REQ"

    DOWNLOADED_WHEEL=""
    WHEEL_SRC_IDX=""

    # Pass 1: Pre-download torch wheel with anti-crawl speed limit (200 KB/s for 15s) via fastest probed mirrors.
    if [ "$TORCH_OK" = "0" ] && command -v curl >/dev/null 2>&1; then
        while IFS='|' read -r M_NAME M_IDX M_HOST M_LAT M_WURL M_WFILE M_WSHA; do
            [ -n "${M_WURL:-}" ] && [ "$M_WURL" != "-" ] && [ -n "${M_WFILE:-}" ] && [ "$M_WFILE" != "-" ] && [ -n "${M_WSHA:-}" ] && [ "$M_WSHA" != "-" ] || continue
            case "$M_WFILE" in
                */*|*\\*|*..*) continue ;;
            esac
            FINAL_WHL="$WHEEL_DIR/$M_WFILE"
            PART_WHL="${FINAL_WHL}.part"
            rm -f -- "$PART_WHL" "$FINAL_WHL"
            echo "[SA_PROGRESS] 使用 ${M_NAME} 下载 PyTorch…"
            echo "Downloading $M_WFILE via $M_NAME (auto-switches if < 200 KB/s for 15s)..." >&2
            if curl -fsSL --connect-timeout 10 --speed-limit 204800 --speed-time 15 --max-time 600 -o "$PART_WHL" "$M_WURL" >&2; then
                VERIFY_OK=0
                if [ -f "$MIRROR_PROBE" ]; then
                    if "$VENV_DIR/bin/python" -X utf8 -u "$MIRROR_PROBE" verify "$PART_WHL" --sha256 "$M_WSHA" >/dev/null 2>&1; then
                        VERIFY_OK=1
                    fi
                elif verify_file_sha256 "$PART_WHL" "$M_WSHA"; then
                    VERIFY_OK=1
                fi
                if [ "$VERIFY_OK" = "1" ]; then
                    mv "$PART_WHL" "$FINAL_WHL"
                    DOWNLOADED_WHEEL="$FINAL_WHL"
                    if [ "$LINUX_CPU" = "0" ]; then
                        WHEEL_SRC_IDX="$M_IDX"
                    fi
                    break
                fi
                echo "Wheel verification failed from $M_NAME; switching mirror..." >&2
            else
                echo "Download from $M_NAME stalled or failed; switching mirror..." >&2
            fi
            rm -f -- "$PART_WHL"
        done < "$TORCH_LIST"
    fi

    # Install local verified torch wheel + remaining deps (numpy, etc.) from fastest PyPI mirrors (zero double-download).
    if [ -n "$DOWNLOADED_WHEEL" ] && [ -f "$DOWNLOADED_WHEEL" ]; then
        if [ -n "$WHEEL_SRC_IDX" ]; then
            while IFS='|' read -r M_NAME M_IDX M_HOST M_LAT M_WURL M_WFILE M_WSHA; do
                [ "$M_IDX" = "$WHEEL_SRC_IDX" ] || continue
                echo "[SA_PROGRESS] 正在通过 ${M_NAME} 安装 PyTorch / NumPy…"
                if pip_install_with_index "$EXTRA_PIP_ARGS" "$M_IDX" "$M_HOST" "$DOWNLOADED_WHEEL" "$OTHER_REQ" && venv_has_deps; then
                    return 0
                fi
                break
            done < "$PYPI_LIST"
        fi
        while IFS='|' read -r M_NAME M_IDX M_HOST M_LAT M_WURL M_WFILE M_WSHA; do
            [ -n "${M_IDX:-}" ] && [ "$M_IDX" != "-" ] || continue
            [ "$M_IDX" = "$WHEEL_SRC_IDX" ] && continue
            echo "[SA_PROGRESS] 正在通过 ${M_NAME} 安装 PyTorch / NumPy…"
            if pip_install_with_index "$EXTRA_PIP_ARGS" "$M_IDX" "$M_HOST" "$DOWNLOADED_WHEEL" "$OTHER_REQ" && venv_has_deps; then
                return 0
            fi
        done < "$PYPI_LIST"
    fi

    # Pass 2: Direct pip fallback (covers already-installed torch, very slow networks < 200 KB/s, or missing curl).
    if [ "$LINUX_CPU" = "1" ]; then
        FIRST_PYPI_IDX="https://mirrors.aliyun.com/pypi/simple/"
        FIRST_PYPI_HOST="mirrors.aliyun.com"
        while IFS='|' read -r M_NAME M_IDX M_HOST M_LAT M_WURL M_WFILE M_WSHA; do
            if [ -n "${M_IDX:-}" ] && [ "$M_IDX" != "-" ]; then
                FIRST_PYPI_IDX="$M_IDX"
                FIRST_PYPI_HOST="${M_HOST:--}"
                break
            fi
        done < "$PYPI_LIST"

        while IFS='|' read -r M_NAME M_IDX M_HOST M_LAT M_WURL M_WFILE M_WSHA; do
            [ -n "${M_IDX:-}" ] && [ "$M_IDX" != "-" ] || continue
            echo "[SA_PROGRESS] 正在通过 ${M_NAME} 安装 PyTorch / NumPy…"
            # shellcheck disable=SC2086
            if "$VENV_DIR/bin/python" -X utf8 -u -m pip install --isolated --prefer-binary --no-warn-script-location --timeout 30 --retries 2 $EXTRA_PIP_ARGS \
                --index-url "$M_IDX" --extra-index-url "$FIRST_PYPI_IDX" \
                -r "$REQ_TXT" && venv_has_deps; then
                return 0
            fi
        done < "$TORCH_LIST"
    fi

    while IFS='|' read -r M_NAME M_IDX M_HOST M_LAT M_WURL M_WFILE M_WSHA; do
        [ -n "${M_IDX:-}" ] && [ "$M_IDX" != "-" ] || continue
        echo "[SA_PROGRESS] 正在通过 ${M_NAME} 安装 PyTorch / NumPy…"
        if pip_install_with_index "$EXTRA_PIP_ARGS" "$M_IDX" "$M_HOST" "" "$OTHER_REQ" && venv_has_deps; then
            return 0
        fi
    done < "$PYPI_LIST"

    return 1
}

install_reqs() {
    echo "[SA_STAGE] INSTALLING_DEPS"
    rm -f -- "$VENV_DIR/.deps_ready"
    unset PIP_REQUIRE_VIRTUALENV PIP_USER PIP_CONFIG_FILE 2>/dev/null || true

    WHEEL_DIR="$VENV_DIR/_wheel_cache_$$"
    rm -rf -- "$WHEEL_DIR"
    mkdir -p "$WHEEL_DIR"

    if run_pip_install_with_mirrors "" "$WHEEL_DIR" && venv_has_deps; then
        rm -rf -- "$WHEEL_DIR"
        date -u '+%Y-%m-%dT%H:%M:%SZ' > "$VENV_DIR/.deps_ready" 2>/dev/null || true
        return 0
    fi

    echo "Dependency verification failed; retrying with --force-reinstall --no-cache-dir..." >&2
    if run_pip_install_with_mirrors "--force-reinstall --no-cache-dir" "$WHEEL_DIR" && venv_has_deps; then
        rm -rf -- "$WHEEL_DIR"
        date -u '+%Y-%m-%dT%H:%M:%SZ' > "$VENV_DIR/.deps_ready" 2>/dev/null || true
        return 0
    fi

    rm -rf -- "$WHEEL_DIR"
    return 1
}

create_venv_with_python() {
    PY_CAND="$1"
    echo "[SA_STAGE] CREATING_VENV"
    echo "Creating venv at $VENV_DIR using $PY_CAND ..." >&2
    mkdir -p "$(dirname -- "$VENV_DIR")"
    if ! "$PY_CAND" -m venv "$VENV_DIR" || ! venv_healthy; then
        echo "Failed to create healthy venv with $PY_CAND; cleaning up $VENV_DIR..." >&2
        rm -rf -- "$VENV_DIR"
        return 1
    fi
    return 0
}

RUN_PYTHON=""

# If user explicitly specified --python / PYTHON3 / SPIREADVISOR_PYTHON:
# - Error clearly if missing.
# - If it already has torch + numpy, use it directly without creating a separate venv.
if [ -n "$EXPLICIT_PYTHON" ]; then
    resolved_exp=$(command -v "$EXPLICIT_PYTHON" 2>/dev/null || true)
    if [ -z "$resolved_exp" ]; then
        echo "[SA_STAGE] NO_PYTHON"
        echo "Error: specified Python not found: $EXPLICIT_PYTHON" >&2
        exit 2
    fi
    if ! is_macos_stub "$resolved_exp" \
        && "$resolved_exp" -c 'import sys, torch, numpy; sys.exit(0 if sys.version_info >= (3, 10) else 1)' >/dev/null 2>&1; then
        RUN_PYTHON="$resolved_exp"
    fi
fi

if [ -z "$RUN_PYTHON" ]; then
    acquire_bootstrap_lock

    if [ -e "$VENV_DIR/bin/python" ] || [ -d "$VENV_DIR" ]; then
        if ! venv_healthy; then
            echo "Existing venv at $VENV_DIR is broken or missing ssl/pip; recreating..." >&2
            rm -rf -- "$VENV_DIR"
        fi
    fi

    if [ ! -x "$VENV_DIR/bin/python" ]; then
        VENV_READY=0
        if PY3=$(find_python3); then
            if create_venv_with_python "$PY3" && install_reqs; then
                VENV_READY=1
            else
                rm -rf -- "$VENV_DIR"
            fi
        fi
        if [ "$VENV_READY" = "0" ] && [ -z "$EXPLICIT_PYTHON" ]; then
            if PY3=$(install_portable_python); then
                if create_venv_with_python "$PY3" && install_reqs; then
                    VENV_READY=1
                else
                    rm -rf -- "$VENV_DIR"
                fi
            else
                echo "[SA_STAGE] NO_PYTHON"
                echo "Error: Python 3.10-3.13 is required and portable Python setup failed." >&2
                exit 2
            fi
        fi
        if [ "$VENV_READY" = "0" ]; then
            echo "[SA_STAGE] INSTALL_FAILED"
            echo "Error: failed to create Python venv or install torch/numpy." >&2
            exit 1
        fi
    elif ! venv_has_deps; then
        echo "Existing venv at $VENV_DIR is missing or has corrupted torch/numpy; repairing requirements..." >&2
        if ! install_reqs; then
            echo "[SA_STAGE] INSTALL_FAILED"
            echo "Error: failed to install torch/numpy into $VENV_DIR." >&2
            exit 1
        fi
    fi

    RUN_PYTHON="$VENV_DIR/bin/python"
    release_bootstrap_lock
fi

echo "[SA_STAGE] STARTING_SERVER"
set -- "$RUN_PYTHON" -X utf8 -u -B "$SERVER_PY" \
    --models-dir "$MODELS_DIR" \
    --vocab-dir "$VOCAB_DIR" \
    --weights "$WEIGHTS" \
    --host "$BIND" \
    --port "$PORT" \
    --device "$DEVICE" \
    --rules-mode "$RULES_MODE"

if [ -n "$EXTRA_MODELS_DIRS" ]; then
    OLD_IFS="$IFS"
    IFS=':'
    for emd in $EXTRA_MODELS_DIRS; do
        if [ -n "$emd" ]; then
            set -- "$@" --extra-models-dir "$emd"
        fi
    done
    IFS="$OLD_IFS"
fi

if [ -n "$CKPT" ]; then
    set -- "$@" --ckpt "$CKPT"
elif [ -n "$MODEL" ] && [ "$MODEL" != "auto" ]; then
    set -- "$@" --model "$MODEL"
fi
if [ "$NO_UX_GUARD" = "1" ]; then
    set -- "$@" --no-ux-guard
fi
if [ "$NO_AUTO_SWITCH" = "1" ]; then
    set -- "$@" --no-auto-switch
fi
if [ "$PARENT_PID" != "0" ] && [ -n "$PARENT_PID" ]; then
    set -- "$@" --parent-pid "$PARENT_PID"
fi
if [ -n "$LOG_FILE" ]; then
    set -- "$@" --log "$LOG_FILE"
fi

exec "$@"
