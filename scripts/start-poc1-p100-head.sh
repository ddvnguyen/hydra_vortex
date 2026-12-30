#!/usr/bin/env bash
# Start the POC-1 P100 engine (llama-shim) and its Hydra.Head. Run this on the P100 VM.
#
# Both processes are pinned to one vCPU. Without pinning, each token wakes a second vCPU and
# the UDS round trip has a 0.52 ms median under load, over the 0.5 ms gate limit; pinned it
# is 0.18 ms (HYDR-9).
#
# usage: start-poc1-p100-head.sh <run-dir> <model.gguf> <core-host> <core-rpc-port> <head-rpc-host:port>
#   <run-dir> holds llama_shim and head/Hydra.Head; sockets, pid files and logs go there too.
# env: HYDRA_PIN_CPU (default: last vCPU), HYDRA_SHIM_CTX (32768), HYDRA_SHIM_SLOTS (4)
set -euo pipefail
[ $# -eq 5 ] || { sed -n '8,10p' "$0" >&2; exit 2; }
run=$(cd "$1" && pwd); model=$2; core_host=$3; core_port=$4; rpc=$5
cpu=${HYDRA_PIN_CPU:-$(($(nproc --all) - 1))}
mkdir -p "$run/logs"
cd "$run"

for name in shim head; do
  if [ -f $name.pid ] && kill -0 "$(cat $name.pid)" 2>/dev/null; then
    echo "$name is already running (pid $(cat $name.pid)); stop it first" >&2; exit 1
  fi
done

rm -f shim.sock
setsid taskset -c "$cpu" ./llama_shim "$model" "$run/shim.sock" --n-gpu-layers 99 \
  --ctx "${HYDRA_SHIM_CTX:-32768}" --slots "${HYDRA_SHIM_SLOTS:-4}" >logs/shim.log 2>&1 </dev/null &
echo $! >shim.pid
# The Head waits for the engine before it registers with Core.
setsid taskset -c "$cpu" head/Hydra.Head "$core_host" "$core_port" "$run/shim.sock" "$rpc" \
  --vram-gib 16 --head-id head-p100 >logs/head.log 2>&1 </dev/null &
echo $! >head.pid
echo "started on vCPU $cpu: shim $(cat shim.pid), head $(cat head.pid)"
