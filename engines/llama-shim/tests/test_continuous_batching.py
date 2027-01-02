#!/usr/bin/env python3
"""
Hermetic integration & regression test suite for llama-shim continuous batching.
Compiles llama_shim.cpp against mock libllama.so and verifies all acceptance criteria:
  1. 4 concurrent requests interleave tokens within 2 decode steps & achieve
     higher aggregate throughput than serialized execution.
  2. 1 paused UDS reader overflows its bounded egress queue and aborts cleanly
     without stalling 3 concurrent healthy readers.
  3. 0x55 ABORT cancels 1 of 4 active requests cleanly (EOS) while preserving
     the other 3 streams and returning the slot to the idle pool.
  4. 5th concurrent request waits in the admission queue and runs cleanly once
     a slot frees without corrupting active KV sequences.
  5. Hybrid/recurrent model (g_needs_ckpt=true) reuses prefix checkpoints under
     4-slot concurrent load without KV corruption or rollback errors.
  6. --slots N reflected in 0x41 ENGINE_INFO, responsive 0x56 SLOT_EVICT during
     active decode, and clean SIGTERM shutdown (0 sampler leaks).
"""

import json
import os
import signal
import socket
import struct
import subprocess
import sys
import tempfile
import threading
import time
from concurrent.futures import ThreadPoolExecutor

MAGIC = 0x4859
OP_ENGINE_INFO = 0x41
OP_EXEC_REQUEST = 0x53
OP_ABORT = 0x55
OP_SLOT_EVICT = 0x56


def recv_exact(sock: socket.socket, n: int) -> bytes:
    buf = bytearray()
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            raise EOFError(f"EOF after {len(buf)}/{n} bytes")
        buf.extend(chunk)
    return bytes(buf)


def send_frame(sock: socket.socket, op: int, key: bytes = b"", payload: bytes = b"", trace: bytes = b""):
    hdr = struct.pack("<HBBHQH", MAGIC, op, 0, len(key), len(payload), len(trace))
    sock.sendall(hdr + key + payload + trace)


def read_response_header(sock: socket.socket):
    rh = recv_exact(sock, 12)
    status = rh[0]
    meta_len = rh[1] | (rh[2] << 8) | (rh[3] << 16)
    payload_len = struct.unpack("<Q", rh[4:12])[0]
    meta = recv_exact(sock, meta_len).decode("utf-8") if meta_len else ""
    return status, meta, payload_len


def engine_info(uds_path: str) -> dict:
    with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as s:
        s.settimeout(5.0)
        s.connect(uds_path)
        send_frame(s, OP_ENGINE_INFO)
        status, meta, _ = read_response_header(s)
        assert status == 0, f"ENGINE_INFO status={status}"
        return json.loads(meta)


def send_abort(uds_path: str, req_id: int, reason: int = 1):
    with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as s:
        s.settimeout(5.0)
        s.connect(uds_path)
        payload = struct.pack("<QB", req_id, reason)
        send_frame(s, OP_ABORT, payload=payload)
        status, _, _ = read_response_header(s)
        assert status == 0, f"ABORT status={status}"


def send_slot_evict(uds_path: str, slot_id: int):
    with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as s:
        s.settimeout(5.0)
        s.connect(uds_path)
        payload = struct.pack("<QQB", slot_id, 0, 1)
        send_frame(s, OP_SLOT_EVICT, payload=payload)
        status, _, _ = read_response_header(s)
        assert status == 0, f"SLOT_EVICT status={status}"


def exec_request(uds_path: str, req_id: int, prompt_or_tokens, max_tokens: int,
                 is_token_ids: bool = False, temperature: float = 0.0,
                 timeout: float = 15.0):
    with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as s:
        s.settimeout(timeout)
        s.connect(uds_path)
        decode_mode = 0x01 if is_token_ids else 0x00
        if is_token_ids:
            trace = b"".join(struct.pack("<i", t) for t in prompt_or_tokens)
        else:
            trace = prompt_or_tokens.encode("utf-8")
        exec_struct = struct.pack("<IBBHQIff", 1, decode_mode, 0, 0, req_id, max_tokens, temperature, 1.0)
        key = str(req_id).encode("utf-8")
        send_frame(s, OP_EXEC_REQUEST, key=key, payload=exec_struct + trace)

        status, meta_str, _ = read_response_header(s)
        assert status == 0, f"req {req_id}: status={status} meta={meta_str}"
        meta = json.loads(meta_str)

        tokens = []
        while True:
            len_bytes = recv_exact(s, 4)
            frame_len = struct.unpack("<I", len_bytes)[0]
            if frame_len == 0:
                break
            frame = recv_exact(s, frame_len)
            ev_req_id, tok_count, _pad, n_past, _logprob = struct.unpack("<QIIQf", frame[:28])
            assert ev_req_id == req_id, f"mismatched req_id {ev_req_id} != {req_id}"
            text = frame[28:].decode("utf-8")
            tokens.append((tok_count, n_past, text))
        return meta, tokens


def start_shim(shim_bin: str, uds_path: str, slots: int = 4, ctx: int = 4096, extra_env=None):
    env = os.environ.copy()
    if extra_env:
        env.update(extra_env)
    proc = subprocess.Popen(
        [shim_bin, "dummy.gguf", uds_path, "--slots", str(slots), "--ctx", str(ctx)],
        env=env,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    deadline = time.time() + 5.0
    while time.time() < deadline:
        if os.path.exists(uds_path):
            try:
                info = engine_info(uds_path)
                if info.get("model_loaded"):
                    return proc
            except Exception:
                pass
        time.sleep(0.05)
    stderr = proc.stderr.read() if proc.stderr else ""
    proc.kill()
    raise RuntimeError(f"shim failed to start: {stderr}")


def stop_shim(proc: subprocess.Popen) -> str:
    proc.send_signal(signal.SIGTERM)
    try:
        _, stderr = proc.communicate(timeout=5.0)
    except subprocess.TimeoutExpired:
        proc.kill()
        _, stderr = proc.communicate()
        raise AssertionError(f"shim did not exit cleanly on SIGTERM:\n{stderr}")
    assert proc.returncode == 0, f"shim exited with code {proc.returncode}:\n{stderr}"
    assert "[mock_llama] ERROR:" not in stderr, f"mock_llama reported error:\n{stderr}"
    return stderr


def test_1_concurrent_interleaving_and_throughput(shim_bin: str, tmpdir: str):
    print("[Test 1] 4-slot concurrent interleaving & throughput...")
    uds = os.path.join(tmpdir, "t1.sock")
    ts_path = os.path.join(tmpdir, "t1_ts.log")
    proc = start_shim(shim_bin, uds, slots=4, extra_env={
        "HYDRA_MOCK_DECODE_MS": "15",
        "HYDRA_SHIM_TOKEN_TS": ts_path,
    })
    try:
        # Single-request baseline (12 tokens -> ~13 decode calls * 15ms ~= 195ms)
        t0 = time.monotonic()
        _, single_toks = exec_request(uds, 100, "alpha beta gamma delta", max_tokens=12)
        t_single = time.monotonic() - t0
        assert len(single_toks) == 12

        # Clear timestamps file or just inspect req IDs 201..204
        t0 = time.monotonic()
        with ThreadPoolExecutor(max_workers=4) as ex:
            futs = [
                ex.submit(exec_request, uds, 201 + i, f"prompt_{i} word_a word_b word_c", 12)
                for i in range(4)
            ]
            results = [f.result() for f in futs]
        t_concurrent = time.monotonic() - t0

        slots_used = {r[0]["slot_id"] for r in results}
        assert len(slots_used) == 4, f"Expected 4 distinct slots, got {slots_used}"
        for i, (meta, toks) in enumerate(results):
            assert len(toks) == 12, f"req {201+i} got {len(toks)} tokens"

        # Verify concurrent wall time is much faster than 4x serialized (should be ~1x..1.8x single)
        assert t_concurrent < t_single * 2.5, (
            f"4 concurrent requests took {t_concurrent:.3f}s vs single {t_single:.3f}s (expected batching speedup)"
        )

        # Verify token interleaving in HYDRA_SHIM_TOKEN_TS:
        # All 4 request IDs must appear within the first 8 token emissions (<= 2 decode steps).
        with open(ts_path) as f:
            lines = [line.strip().split() for line in f if line.strip()]
        conc_events = [(int(r), int(tok), int(ns)) for r, tok, ns in lines if 201 <= int(r) <= 204]
        assert len(conc_events) == 48, f"Expected 48 token events, got {len(conc_events)}"
        first_two_steps_reqs = {r for r, _, _ in conc_events[:8]}
        assert first_two_steps_reqs == {201, 202, 203, 204}, (
            f"Expected all 4 requests interleaved within 2 decode steps, saw {first_two_steps_reqs}"
        )
        print(f"  PASS: single={t_single*1000:.0f}ms, 4x_concurrent={t_concurrent*1000:.0f}ms, "
              f"slots={sorted(slots_used)}")
    finally:
        stderr = stop_shim(proc)
        assert "max_seqs_in_batch=4" in stderr, f"Expected max_seqs_in_batch=4 in stderr:\n{stderr}"


def test_2_slow_reader_isolation(shim_bin: str, tmpdir: str):
    print("[Test 2] Slow/paused UDS reader isolation & egress overflow abort...")
    uds = os.path.join(tmpdir, "t2.sock")
    proc = start_shim(shim_bin, uds, slots=4, ctx=16384, extra_env={
        "HYDRA_MOCK_DECODE_MS": "1",
        "HYDRA_MOCK_PIECE_PAD": "480",
        "HYDRA_SHIM_MAX_EGRESS_FRAMES": "16",
    })
    try:
        # Open 1 paused reader that sends EXEC_REQUEST with 3000 tokens and NEVER reads.
        paused = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        paused.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 4096)
        paused.connect(uds)
        trace = b"paused reader prompt"
        exec_struct = struct.pack("<IBBHQIff", 1, 0, 0, 0, 301, 3000, 0.0, 1.0)
        send_frame(paused, OP_EXEC_REQUEST, key=b"301", payload=exec_struct + trace)

        # Immediately launch 3 healthy concurrent readers
        t0 = time.monotonic()
        with ThreadPoolExecutor(max_workers=3) as ex:
            futs = [
                ex.submit(exec_request, uds, 302 + i, f"healthy_{i} one two", 30)
                for i in range(3)
            ]
            healthy_results = [f.result() for f in futs]
        elapsed = time.monotonic() - t0

        for i, (_, toks) in enumerate(healthy_results):
            assert len(toks) == 30, f"healthy req {302+i} got {len(toks)} tokens"

        # Wait until the paused slot fills the kernel buffer + 16-frame egress queue and aborts
        # (212KB kernel buffer / ~512B frame ~= 420 frames + 16 egress frames ~= 450ms at 1ms/decode)
        time.sleep(1.0)
        paused.close()
        print(f"  PASS: 3 healthy requests completed in {elapsed*1000:.0f}ms while 1 reader paused")
    finally:
        stderr = stop_shim(proc)
        assert "egress overflow" in stderr, (
            f"Expected egress overflow abort for paused reader:\n{stderr}"
        )


def test_3_midstream_abort_and_slot_reuse(shim_bin: str, tmpdir: str):
    print("[Test 3] Mid-stream 0x55 ABORT & slot return to idle pool...")
    uds = os.path.join(tmpdir, "t3.sock")
    proc = start_shim(shim_bin, uds, slots=4, extra_env={
        "HYDRA_MOCK_DECODE_MS": "15",
    })
    try:
        abort_sent = threading.Event()

        def abort_after_delay():
            time.sleep(0.08)
            send_abort(uds, 402)
            abort_sent.set()

        t_ab = threading.Thread(target=abort_after_delay)
        t_ab.start()

        with ThreadPoolExecutor(max_workers=4) as ex:
            futs = {
                401 + i: ex.submit(exec_request, uds, 401 + i, f"abort_test_{i} a b c", 30)
                for i in range(4)
            }
            res = {k: f.result() for k, f in futs.items()}
        t_ab.join()
        assert abort_sent.is_set()

        # Request 402 should have stopped early with clean EOS, while 401, 403, 404 finished all 30 tokens
        assert len(res[402][1]) < 30, f"Expected aborted req 402 < 30 tokens, got {len(res[402][1])}"
        for rid in (401, 403, 404):
            assert len(res[rid][1]) == 30, f"Expected healthy req {rid} == 30 tokens, got {len(res[rid][1])}"

        # Confirm the aborted slot is back in the idle pool by running 4 more concurrent requests
        with ThreadPoolExecutor(max_workers=4) as ex:
            futs2 = [ex.submit(exec_request, uds, 410 + i, f"followup_{i} x y", 5) for i in range(4)]
            res2 = [f.result() for f in futs2]
        assert len({r[0]["slot_id"] for r in res2}) == 4
        print(f"  PASS: req 402 aborted at {len(res[402][1])} tokens; others completed 30/30; all 4 slots reusable")
    finally:
        stop_shim(proc)


def test_4_admission_queue_five_requests(shim_bin: str, tmpdir: str):
    print("[Test 4] 5 concurrent requests on --slots 4 (admission queue)...")
    uds = os.path.join(tmpdir, "t4.sock")
    proc = start_shim(shim_bin, uds, slots=4, extra_env={
        "HYDRA_MOCK_DECODE_MS": "10",
    })
    try:
        with ThreadPoolExecutor(max_workers=5) as ex:
            futs = [
                ex.submit(exec_request, uds, 501 + i, f"queue_req_{i} p q r", 10)
                for i in range(5)
            ]
            results = [f.result() for f in futs]
        for i, (_, toks) in enumerate(results):
            assert len(toks) == 10, f"req {501+i} got {len(toks)} tokens"
        print("  PASS: all 5 requests completed cleanly without KV corruption")
    finally:
        stop_shim(proc)


def test_5_hybrid_checkpoints_under_concurrent_load(shim_bin: str, tmpdir: str):
    print("[Test 5] Hybrid/recurrent checkpoint reuse under 4-slot concurrent load...")
    uds = os.path.join(tmpdir, "t5.sock")
    proc = start_shim(shim_bin, uds, slots=4, ctx=8192, extra_env={
        "HYDRA_MOCK_HYBRID": "1",
        "HYDRA_MOCK_DECODE_MS": "5",
    })
    try:
        # Shared 256-token system prefix (> kBlockTokens=128) + unique suffix per conversation
        sys_prefix = [100 + (i % 50) for i in range(256)]

        # Round 1: populate all 4 slots concurrently with shared prefix + distinct turns
        with ThreadPoolExecutor(max_workers=4) as ex:
            futs1 = [
                ex.submit(exec_request, uds, 601 + i, sys_prefix + [500 + i * 10 + j for j in range(40)], 8, True)
                for i in range(4)
            ]
            r1 = [f.result() for f in futs1]
        for _, toks in r1:
            assert len(toks) == 8

        # Round 2: send 4 concurrent follow-ups that diverge right after the 256-token prefix,
        # forcing hybrid checkpoint rollback (llama_state_seq_set_data_ext + llama_memory_seq_rm)
        with ThreadPoolExecutor(max_workers=4) as ex:
            futs2 = [
                ex.submit(exec_request, uds, 611 + i, sys_prefix + [900 + i * 10 + j for j in range(30)], 8, True)
                for i in range(4)
            ]
            r2 = [f.result() for f in futs2]

        cached_counts = [meta["cached_tokens"] for meta, _ in r2]
        assert all(c == 256 for c in cached_counts), f"Expected 256 cached tokens on all 4 slots, got {cached_counts}"
        for _, toks in r2:
            assert len(toks) == 8
        print(f"  PASS: hybrid checkpoints restored cleanly across 4 concurrent slots (cached={cached_counts})")
    finally:
        stop_shim(proc)


def test_6_slots_n_and_responsive_control_opcodes(shim_bin: str, tmpdir: str):
    print("[Test 6] --slots 6 ENGINE_INFO, responsive control opcodes, and SLOT_EVICT...")
    uds = os.path.join(tmpdir, "t6.sock")
    proc = start_shim(shim_bin, uds, slots=6, ctx=6144, extra_env={
        "HYDRA_MOCK_DECODE_MS": "20",
    })
    try:
        info = engine_info(uds)
        assert info["slots"] == 6, f"Expected slots=6, got {info}"

        # Start a slow decode on 1 slot, then verify ENGINE_INFO and SLOT_EVICT respond fast (<200ms)
        with ThreadPoolExecutor(max_workers=2) as ex:
            fut = ex.submit(exec_request, uds, 701, "control opcode test prompt", 20)
            time.sleep(0.05)

            t0 = time.monotonic()
            info2 = engine_info(uds)
            t_info = time.monotonic() - t0
            assert info2["slots"] == 6
            assert t_info < 0.2, f"ENGINE_INFO blocked during decode: {t_info:.3f}s"

            t0 = time.monotonic()
            send_slot_evict(uds, 5)
            t_evict = time.monotonic() - t0
            assert t_evict < 0.2, f"SLOT_EVICT blocked during decode: {t_evict:.3f}s"

            _, toks = fut.result()
            assert len(toks) == 20
        print(f"  PASS: slots=6, ENGINE_INFO={t_info*1000:.1f}ms, SLOT_EVICT={t_evict*1000:.1f}ms during active decode")
    finally:
        stop_shim(proc)


def test_7_connection_churn_and_stalled_client_sigterm(shim_bin: str, tmpdir: str):
    print("[Test 7] Connection churn memory & SIGTERM with stalled clients...")
    uds = os.path.join(tmpdir, "t7.sock")
    proc = start_shim(shim_bin, uds)

    def vm_kb():
        with open(f"/proc/{proc.pid}/status") as f:
            return next(int(line.split()[1]) for line in f if line.startswith("VmSize:"))

    for _ in range(200):
        engine_info(uds)
    before = vm_kb()
    for _ in range(1000):
        engine_info(uds)
    growth = vm_kb() - before
    # An unjoined thread keeps its stack (~8 MiB); 1000 of them is ~8 GiB.
    assert growth < 1024 * 1024, f"VmSize grew {growth} kB over 1000 connections"

    # Control client that never reads, so the shim blocks in write().
    stalled = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    stalled.connect(uds)
    stalled.setblocking(False)
    frame = struct.pack("<HBBHQH", MAGIC, OP_ENGINE_INFO, 0, 0, 0, 0)
    try:
        for _ in range(200000):
            stalled.send(frame)
    except BlockingIOError:
        pass
    # Client stuck mid-header.
    partial = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    partial.connect(uds)
    partial.sendall(frame[:5])
    time.sleep(0.3)
    stop_shim(proc)
    stalled.close()
    partial.close()
    print(f"  PASS: VmSize growth {growth} kB; clean SIGTERM with stalled clients")


def main():
    if len(sys.argv) < 2:
        print(f"Usage: {sys.argv[0]} <path-to-llama_shim-binary>")
        return 1
    shim_bin = sys.argv[1]
    with tempfile.TemporaryDirectory(prefix="llama_shim_test_") as tmpdir:
        test_1_concurrent_interleaving_and_throughput(shim_bin, tmpdir)
        test_2_slow_reader_isolation(shim_bin, tmpdir)
        test_3_midstream_abort_and_slot_reuse(shim_bin, tmpdir)
        test_4_admission_queue_five_requests(shim_bin, tmpdir)
        test_5_hybrid_checkpoints_under_concurrent_load(shim_bin, tmpdir)
        test_6_slots_n_and_responsive_control_opcodes(shim_bin, tmpdir)
        test_7_connection_churn_and_stalled_client_sigterm(shim_bin, tmpdir)
    print("\nALL 7 CONTINUOUS-BATCHING TESTS PASSED!")
    return 0


if __name__ == "__main__":
    sys.exit(main())
