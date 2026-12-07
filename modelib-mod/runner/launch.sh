#!/bin/sh
# Launch the Modelib.SpireNet Python runner on macOS or Linux.
# Reuses ~/.spireadvisor/venv (zero extra download if SpireAdvisor is installed) or
# bootstraps a venv using mirror_probe.py fastest-mirror + anti-crawl curl download.
set -eu

RUNNER_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
MOD_DIR=$(CDPATH= cd -- "$RUNNER_DIR/.." && pwd)
RUNNER_PY="$RUNNER_DIR/spirenet_modelib_runner.py"
REQ_TXT="$RUNNER_DIR/requirements.txt"
MIRROR_PROBE="$RUNNER_DIR/mirror_probe.py"
BASE_DIR="${SPIREADVISOR_HOME:-$HOME/.spireadvisor}"
VENV_DIR="${SPIREADVISOR_VENV:-$BASE_DIR/venv}"

export PYTHONUTF8=1
export PYTHONUNBUFFERED=1

has_deps() {
    [ -n "$1" ] && [ -x "$1" ] && "$1" -X utf8 -c 'import sys, torch, numpy; sys.exit(0 if sys.version_info >= (3, 10) else 1)' >/dev/null 2>&1
}

find_ready_python() {
    for cand in "${SPIRENET_PYTHON:-}" "${SPIREADVISOR_PYTHON:-}" "${MODELIB_PYTHON:-}" "$VENV_DIR/bin/python" "$MOD_DIR/.venv/bin/python"; do
        if [ -n "$cand" ] && has_deps "$cand"; then
            printf '%s\n' "$cand"
            return 0
        fi
    done
    return 1
}

find_base_python() {
    for cand in "$BASE_DIR/python/bin/python3" python3.11 python3.12 python3.10 python3.13 python3 /opt/homebrew/bin/python3 /usr/local/bin/python3; do
        resolved=$(command -v "$cand" 2>/dev/null || true)
        if [ -n "$resolved" ] && "$resolved" -c 'import sys, venv, ssl; v=sys.version_info[:2]; sys.exit(0 if (3,10)<=v<=(3,13) else 1)' >/dev/null 2>&1; then
            printf '%s\n' "$resolved"
            return 0
        fi
    done
    return 1
}

install_deps() {
    PY="$1"
    WHEEL_DIR="$VENV_DIR/_wheel_cache_modelib_$$"
    rm -rf -- "$WHEEL_DIR"
    mkdir -p "$WHEEL_DIR"
    unset PIP_REQUIRE_VIRTUALENV PIP_USER PIP_CONFIG_FILE 2>/dev/null || true

    LINUX_CPU=0
    if [ "$(uname -s)" = "Linux" ] && ! command -v nvidia-smi >/dev/null 2>&1; then
        LINUX_CPU=1
    fi

    PYPI_LIST="$WHEEL_DIR/_pypi.txt"
    TORCH_LIST="$WHEEL_DIR/_torch.txt"
    OTHER_REQ="$WHEEL_DIR/_other.txt"

    if [ -f "$MIRROR_PROBE" ]; then
        if [ "$LINUX_CPU" = "1" ]; then
            "$PY" -X utf8 -u "$MIRROR_PROBE" probe --mode pypi --no-wheel --out "$PYPI_LIST" >/dev/null 2>&1 || true
            "$PY" -X utf8 -u "$MIRROR_PROBE" probe --mode pytorch-cpu --out "$TORCH_LIST" >/dev/null 2>&1 || true
        else
            "$PY" -X utf8 -u "$MIRROR_PROBE" probe --mode pypi --out "$PYPI_LIST" >/dev/null 2>&1 || true
            cp "$PYPI_LIST" "$TORCH_LIST" 2>/dev/null || true
        fi
    fi
    if [ ! -s "$PYPI_LIST" ]; then
        cat > "$PYPI_LIST" <<'EOF'
阿里云镜像|https://mirrors.aliyun.com/pypi/simple/|mirrors.aliyun.com|-1|-|-|-
腾讯云镜像|https://mirrors.cloud.tencent.com/pypi/simple/|mirrors.cloud.tencent.com|-1|-|-|-
官方 PyPI|https://pypi.org/simple/|pypi.org|-1|-|-|-
EOF
    fi
    if [ ! -s "$TORCH_LIST" ]; then
        cp "$PYPI_LIST" "$TORCH_LIST"
    fi

    "$PY" -X utf8 -c '
import re, sys
kept = [l.strip() for l in open(sys.argv[1], encoding="utf-8") if l.strip() and not l.strip().startswith("#") and not re.match(r"^torch($|[\s\[<>=!~;])", l.strip(), re.I)]
open(sys.argv[2], "w", encoding="utf-8").write(("\n".join(kept) + "\n") if kept else "")
' "$REQ_TXT" "$OTHER_REQ"

    WHL=""
    if command -v curl >/dev/null 2>&1; then
        while IFS='|' read -r M_NAME M_IDX M_HOST M_LAT M_WURL M_WFILE M_WSHA; do
            [ -n "${M_WURL:-}" ] && [ "$M_WURL" != "-" ] && [ -n "${M_WFILE:-}" ] && [ "$M_WFILE" != "-" ] && [ -n "${M_WSHA:-}" ] && [ "$M_WSHA" != "-" ] || continue
            case "$M_WFILE" in
                */*|*\\*|*..*) continue ;;
            esac
            PART="$WHEEL_DIR/${M_WFILE}.part"
            FINAL="$WHEEL_DIR/$M_WFILE"
            if curl -fsSL --connect-timeout 10 --speed-limit 204800 --speed-time 15 --max-time 600 -o "$PART" "$M_WURL" >&2; then
                if [ -f "$MIRROR_PROBE" ] && "$PY" -X utf8 -u "$MIRROR_PROBE" verify "$PART" --sha256 "$M_WSHA" >/dev/null 2>&1; then
                    mv "$PART" "$FINAL"
                    WHL="$FINAL"
                    break
                fi
            fi
            rm -f -- "$PART"
        done < "$TORCH_LIST"
    fi

    OK=0
    while IFS='|' read -r M_NAME M_IDX M_HOST M_LAT M_WURL M_WFILE M_WSHA; do
        [ -n "${M_IDX:-}" ] && [ "$M_IDX" != "-" ] || continue
        if [ -n "$WHL" ] && [ -f "$WHL" ]; then
            if [ -s "$OTHER_REQ" ]; then
                "$PY" -X utf8 -u -m pip install --isolated --prefer-binary --no-warn-script-location --timeout 30 --retries 2 -i "$M_IDX" "$WHL" -r "$OTHER_REQ" && has_deps "$PY" && { OK=1; break; }
            else
                "$PY" -X utf8 -u -m pip install --isolated --prefer-binary --no-warn-script-location --timeout 30 --retries 2 -i "$M_IDX" "$WHL" && has_deps "$PY" && { OK=1; break; }
            fi
        else
            "$PY" -X utf8 -u -m pip install --isolated --prefer-binary --no-warn-script-location --timeout 30 --retries 2 -i "$M_IDX" -r "$REQ_TXT" && has_deps "$PY" && { OK=1; break; }
        fi
    done < "$PYPI_LIST"

    rm -rf -- "$WHEEL_DIR"
    [ "$OK" = "1" ]
}

RUN_PY=""
if RUN_PY=$(find_ready_python); then
    exec "$RUN_PY" -X utf8 -u "$RUNNER_PY"
fi

BASE_PY=""
if ! BASE_PY=$(find_base_python); then
    echo "[Modelib.SpireNet] Python 3.10-3.13 not found; install Python 3.11/3.12 or set SPIRENET_PYTHON." >&2
    exit 2
fi

mkdir -p "$(dirname -- "$VENV_DIR")"
if [ ! -x "$VENV_DIR/bin/python" ]; then
    "$BASE_PY" -m venv "$VENV_DIR"
fi
install_deps "$VENV_DIR/bin/python" || exit 1
exec "$VENV_DIR/bin/python" -X utf8 -u "$RUNNER_PY"
