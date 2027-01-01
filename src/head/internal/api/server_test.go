package api

import (
	"encoding/json"
	"errors"
	"io"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/ddvnguyen/hydra_vortex/hydra-head/internal/config"
	"github.com/ddvnguyen/hydra_vortex/hydra-head/internal/process"
	"github.com/ddvnguyen/hydra_vortex/hydra-head/internal/registry"
)

func setupTestServer(t *testing.T, authToken string) (*Server, func()) {
	tmpDir := t.TempDir()

	mockBinary := filepath.Join(tmpDir, "mock-server")
	script := `#!/bin/bash
echo "mock server"
sleep 10
`
	if err := os.WriteFile(mockBinary, []byte(script), 0755); err != nil {
		t.Fatal(err)
	}

	cfg := &config.Config{
		Node: config.NodeConfig{Name: "test"},
		Llama: config.LlamaConfig{
			Binary:     mockBinary,
			WorkingDir: tmpDir,
			Host:       "127.0.0.1",
			Port:       18080,
			RPCPort:    19503,
			Params:     map[string]any{},
			Env:        map[string]string{},
		},
		Readiness: config.ReadinessConfig{
			Sentinels:  []string{"mock server"},
			TimeoutSec: 60,
		},
	}

	logger := slog.New(slog.NewTextHandler(os.Stdout, nil))
	manager := process.NewManager(cfg, logger, nil)
	regMgr := registry.NewManager(logger, tmpDir)

	server := NewServer(cfg, manager, regMgr, logger, authToken)

	cleanup := func() {
		manager.Shutdown()
	}

	return server, cleanup
}

// startLlamaAndWaitReady starts the llama process and blocks until it is
// marked READY (the mock prints its sentinel on stdout immediately).
func startLlamaAndWaitReady(t *testing.T, server *Server) {
	t.Helper()
	if err := server.manager.StartLlama(); err != nil {
		t.Fatal(err)
	}
	deadline := time.Now().Add(3 * time.Second)
	for time.Now().Before(deadline) {
		if info, err := server.manager.GetProcessInfo("llama"); err == nil && info.Ready {
			return
		}
		time.Sleep(10 * time.Millisecond)
	}
	t.Fatal("llama did not become ready within 3s")
}

func TestStatusEndpoint(t *testing.T) {
	server, cleanup := setupTestServer(t, "test-token")
	defer cleanup()

	req := httptest.NewRequest(http.MethodGet, "/status", nil)
	w := httptest.NewRecorder()

	server.ServeHTTP(w, req)

	if w.Code != http.StatusServiceUnavailable {
		t.Errorf("expected 503 before llama ready, got %d", w.Code)
	}

	startLlamaAndWaitReady(t, server)

	req = httptest.NewRequest(http.MethodGet, "/status", nil)
	w = httptest.NewRecorder()

	server.ServeHTTP(w, req)

	if w.Code != http.StatusOK {
		t.Errorf("expected status 200 after ready, got %d", w.Code)
	}

	var response map[string]any
	if err := json.Unmarshal(w.Body.Bytes(), &response); err != nil {
		t.Fatal(err)
	}

	if _, ok := response["processes"]; !ok {
		t.Error("expected processes in response")
	}
	healthResp, ok := response["health"].(map[string]any)
	if !ok {
		t.Fatal("expected health in response")
	}
	if healthResp["ready"] != true {
		t.Errorf("expected health.ready=true, got %v", healthResp["ready"])
	}
}

func TestConfigEndpoint(t *testing.T) {
	server, cleanup := setupTestServer(t, "test-token")
	defer cleanup()

	req := httptest.NewRequest(http.MethodGet, "/config", nil)
	w := httptest.NewRecorder()

	server.ServeHTTP(w, req)

	if w.Code != http.StatusOK {
		t.Errorf("expected status 200, got %d", w.Code)
	}

	var cfg config.Config
	if err := json.Unmarshal(w.Body.Bytes(), &cfg); err != nil {
		t.Fatal(err)
	}

	if cfg.Node.Name != "test" {
		t.Errorf("expected node.name=test, got %s", cfg.Node.Name)
	}
}

func TestHealthEndpoint(t *testing.T) {
	server, cleanup := setupTestServer(t, "test-token")
	defer cleanup()

	req := httptest.NewRequest(http.MethodGet, "/health", nil)
	w := httptest.NewRecorder()

	server.ServeHTTP(w, req)

	if w.Code != http.StatusOK {
		t.Errorf("expected status 200, got %d", w.Code)
	}

	var response map[string]any
	if err := json.Unmarshal(w.Body.Bytes(), &response); err != nil {
		t.Fatal(err)
	}

	if response["status"] != "ok" {
		t.Errorf("expected status=ok, got %v", response["status"])
	}
	if response["node"] != "test" {
		t.Errorf("expected node=test, got %v", response["node"])
	}
}

func TestRestartEndpointRequiresAuth(t *testing.T) {
	server, cleanup := setupTestServer(t, "test-token")
	defer cleanup()

	// Test without auth token
	req := httptest.NewRequest(http.MethodPost, "/restart", nil)
	w := httptest.NewRecorder()

	server.ServeHTTP(w, req)

	if w.Code != http.StatusUnauthorized {
		t.Errorf("expected status 401, got %d", w.Code)
	}
}

func TestRestartEndpointWithAuth(t *testing.T) {
	server, cleanup := setupTestServer(t, "test-token")
	defer cleanup()

	// Test with valid auth token
	req := httptest.NewRequest(http.MethodPost, "/restart", nil)
	req.Header.Set("Authorization", "Bearer test-token")
	w := httptest.NewRecorder()

	server.ServeHTTP(w, req)

	if w.Code != http.StatusOK {
		t.Errorf("expected status 200, got %d", w.Code)
	}

	var response map[string]string
	if err := json.Unmarshal(w.Body.Bytes(), &response); err != nil {
		t.Fatal(err)
	}

	if response["status"] != "restarted" {
		t.Errorf("expected status=restarted, got %s", response["status"])
	}
}

func TestRestartEndpointWithInvalidAuth(t *testing.T) {
	server, cleanup := setupTestServer(t, "test-token")
	defer cleanup()

	// Test with invalid auth token
	req := httptest.NewRequest(http.MethodPost, "/restart", nil)
	req.Header.Set("Authorization", "Bearer wrong-token")
	w := httptest.NewRecorder()

	server.ServeHTTP(w, req)

	if w.Code != http.StatusUnauthorized {
		t.Errorf("expected status 401, got %d", w.Code)
	}
}

func TestAuthFailClosed(t *testing.T) {
	// Test that server with empty token denies access
	server, cleanup := setupTestServer(t, "")
	defer cleanup()

	req := httptest.NewRequest(http.MethodPost, "/restart", nil)
	w := httptest.NewRecorder()

	server.ServeHTTP(w, req)

	if w.Code != http.StatusUnauthorized {
		t.Errorf("expected status 401 (fail-closed), got %d", w.Code)
	}
}

func TestPathValidation(t *testing.T) {
	server, cleanup := setupTestServer(t, "test-token")
	defer cleanup()

	tests := []struct {
		path     string
		expected bool
	}{
		{"/opt/hydra/bin/llama-server", true},
		{"/opt/hydra/bin/../etc/passwd", false},
		{"/usr/local/bin/test", true},
		{"/home/hydra/bin/test", true},
		{"/etc/passwd", false},
		{"/tmp/test", false},
		{"/opt/hydra/bin/../../etc/passwd", false},
	}

	for _, tt := range tests {
		result := server.isPathAllowed(tt.path)
		if result != tt.expected {
			t.Errorf("isPathAllowed(%q) = %v, expected %v", tt.path, result, tt.expected)
		}
	}
}

func TestStatusConcurrentChecksumCache(t *testing.T) {
	tmpDir := t.TempDir()
	binPath := filepath.Join(tmpDir, "llama-server")
	if err := os.WriteFile(binPath, []byte("binary-v1"), 0o755); err != nil {
		t.Fatal(err)
	}
	wantV1, err := registry.ComputeChecksum(binPath)
	if err != nil {
		t.Fatal(err)
	}
	const wantDigest = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
	if err := registry.RecordDigest(binPath, wantDigest); err != nil {
		t.Fatal(err)
	}

	cfg := &config.Config{
		Node: config.NodeConfig{Name: "test"},
		Binaries: map[string]config.BinaryConfig{
			"llama-server": {
				Source: "ghcr.io/ddvnguyen/llama-server:test",
				Dest:   binPath,
			},
		},
	}

	var hashCalls atomic.Int32
	countingHasher := func(path string) (string, error) {
		hashCalls.Add(1)
		// Brief delay so concurrent cold requests overlap inside singleflight.
		time.Sleep(25 * time.Millisecond)
		return registry.ComputeChecksum(path)
	}

	logger := slog.New(slog.NewTextHandler(io.Discard, nil))
	manager := process.NewManager(cfg, logger, nil)
	defer manager.Shutdown()
	regMgr := registry.NewManager(logger, tmpDir)
	server := newServer(cfg, manager, regMgr, logger, "test-token", countingHasher, false)

	runConcurrent := func(n int, expectedChecksum string) {
		t.Helper()
		var wg sync.WaitGroup
		start := make(chan struct{})
		errs := make(chan error, n)
		for i := 0; i < n; i++ {
			wg.Add(1)
			go func() {
				defer wg.Done()
				<-start
				req := httptest.NewRequest(http.MethodGet, "/status", nil)
				w := httptest.NewRecorder()
				server.ServeHTTP(w, req)

				var resp struct {
					Binaries map[string]struct {
						OnDiskChecksum string `json:"on_disk_checksum"`
						PulledDigest   string `json:"pulled_digest"`
					} `json:"binaries"`
				}
				if err := json.Unmarshal(w.Body.Bytes(), &resp); err != nil {
					errs <- err
					return
				}
				bi := resp.Binaries["llama-server"]
				if bi.OnDiskChecksum != expectedChecksum {
					errs <- errors.New("unexpected checksum: got " + bi.OnDiskChecksum + ", want " + expectedChecksum)
					return
				}
				if bi.PulledDigest != wantDigest {
					errs <- errors.New("unexpected pulled_digest: got " + bi.PulledDigest + ", want " + wantDigest)
					return
				}
			}()
		}
		close(start)
		wg.Wait()
		close(errs)
		for err := range errs {
			t.Fatal(err)
		}
	}

	// Cold cache: 32 concurrent GET /status requests should trigger only 1 hash computation.
	runConcurrent(32, wantV1)
	if got := hashCalls.Load(); got != 1 {
		t.Fatalf("expected 1 hash call on cold concurrent burst, got %d", got)
	}

	// Warm cache: another concurrent burst should trigger 0 additional hash computations.
	runConcurrent(32, wantV1)
	if got := hashCalls.Load(); got != 1 {
		t.Fatalf("expected hash call count to remain 1 on warm burst, got %d", got)
	}

	// Modify binary (size and mtime change): next concurrent burst should re-hash exactly once.
	if err := os.WriteFile(binPath, []byte("binary-v2-longer-content"), 0o755); err != nil {
		t.Fatal(err)
	}
	wantV2, err := registry.ComputeChecksum(binPath)
	if err != nil {
		t.Fatal(err)
	}
	runConcurrent(32, wantV2)
	if got := hashCalls.Load(); got != 2 {
		t.Fatalf("expected 2 total hash calls after binary modification, got %d", got)
	}
}

func TestStatusChecksumPrewarmAndEdgeCases(t *testing.T) {
	t.Run("NewServer prewarms checksum cache in background", func(t *testing.T) {
		tmpDir := t.TempDir()
		binPath := filepath.Join(tmpDir, "llama-server")
		if err := os.WriteFile(binPath, []byte("prewarm-binary"), 0o755); err != nil {
			t.Fatal(err)
		}
		want, err := registry.ComputeChecksum(binPath)
		if err != nil {
			t.Fatal(err)
		}
		cfg := &config.Config{
			Node: config.NodeConfig{Name: "test"},
			Binaries: map[string]config.BinaryConfig{
				"llama-server": {
					Source: "ghcr.io/ddvnguyen/llama-server:test",
					Dest:   binPath,
				},
			},
		}
		logger := slog.New(slog.NewTextHandler(io.Discard, nil))
		manager := process.NewManager(cfg, logger, nil)
		defer manager.Shutdown()
		regMgr := registry.NewManager(logger, tmpDir)
		server := NewServer(cfg, manager, regMgr, logger, "test-token")

		deadline := time.Now().Add(2 * time.Second)
		for time.Now().Before(deadline) {
			server.checksumMu.RLock()
			cc, ok := server.checksumCache["llama-server"]
			server.checksumMu.RUnlock()
			if ok && cc.checksum == want {
				return
			}
			time.Sleep(5 * time.Millisecond)
		}
		t.Fatalf("expected NewServer to prewarm checksumCache for llama-server")
	})

	t.Run("missing binary leaves on_disk_checksum empty without caching", func(t *testing.T) {
		tmpDir := t.TempDir()
		missingPath := filepath.Join(tmpDir, "does-not-exist")
		cfg := &config.Config{
			Node: config.NodeConfig{Name: "test"},
			Binaries: map[string]config.BinaryConfig{
				"llama-server": {
					Source: "ghcr.io/ddvnguyen/llama-server:test",
					Dest:   missingPath,
				},
			},
		}
		logger := slog.New(slog.NewTextHandler(io.Discard, nil))
		manager := process.NewManager(cfg, logger, nil)
		defer manager.Shutdown()
		server := newServer(cfg, manager, nil, logger, "test-token", registry.ComputeChecksum, false)

		if got := server.getOnDiskChecksum("llama-server", missingPath); got != "" {
			t.Fatalf("expected empty checksum for missing file, got %q", got)
		}
		server.checksumMu.RLock()
		_, cached := server.checksumCache["llama-server"]
		server.checksumMu.RUnlock()
		if cached {
			t.Fatal("expected missing file not to populate checksumCache")
		}
	})

	t.Run("hash error leaves on_disk_checksum empty without caching error", func(t *testing.T) {
		tmpDir := t.TempDir()
		binPath := filepath.Join(tmpDir, "llama-server")
		if err := os.WriteFile(binPath, []byte("flaky-binary"), 0o755); err != nil {
			t.Fatal(err)
		}
		want, err := registry.ComputeChecksum(binPath)
		if err != nil {
			t.Fatal(err)
		}

		var failFirst atomic.Bool
		failFirst.Store(true)
		flakyHasher := func(path string) (string, error) {
			if failFirst.Swap(false) {
				return "", errors.New("transient read error")
			}
			return registry.ComputeChecksum(path)
		}

		cfg := &config.Config{
			Node: config.NodeConfig{Name: "test"},
			Binaries: map[string]config.BinaryConfig{
				"llama-server": {
					Source: "ghcr.io/ddvnguyen/llama-server:test",
					Dest:   binPath,
				},
			},
		}
		logger := slog.New(slog.NewTextHandler(io.Discard, nil))
		manager := process.NewManager(cfg, logger, nil)
		defer manager.Shutdown()
		server := newServer(cfg, manager, nil, logger, "test-token", flakyHasher, false)

		if got := server.getOnDiskChecksum("llama-server", binPath); got != "" {
			t.Fatalf("expected empty checksum on hash error, got %q", got)
		}
		server.checksumMu.RLock()
		_, cached := server.checksumCache["llama-server"]
		server.checksumMu.RUnlock()
		if cached {
			t.Fatal("expected failed hash not to populate checksumCache")
		}

		// Subsequent call should retry and succeed.
		if got := server.getOnDiskChecksum("llama-server", binPath); got != want {
			t.Fatalf("expected %q after retry, got %q", want, got)
		}
	})
}

func BenchmarkStatusWarm(b *testing.B) {
	tmpDir := b.TempDir()
	binPath := filepath.Join(tmpDir, "llama-server")
	if err := os.WriteFile(binPath, make([]byte, 1<<20), 0o755); err != nil {
		b.Fatal(err)
	}
	if err := registry.RecordDigest(binPath, "sha256:2222222222222222222222222222222222222222222222222222222222222222"); err != nil {
		b.Fatal(err)
	}

	cfg := &config.Config{
		Node: config.NodeConfig{Name: "bench"},
		Binaries: map[string]config.BinaryConfig{
			"llama-server": {
				Source: "ghcr.io/ddvnguyen/llama-server:bench",
				Dest:   binPath,
			},
		},
	}

	var hashCalls atomic.Int64
	countingHasher := func(path string) (string, error) {
		hashCalls.Add(1)
		return registry.ComputeChecksum(path)
	}

	logger := slog.New(slog.NewTextHandler(io.Discard, nil))
	manager := process.NewManager(cfg, logger, nil)
	defer manager.Shutdown()
	regMgr := registry.NewManager(logger, tmpDir)
	server := newServer(cfg, manager, regMgr, logger, "test-token", countingHasher, false)

	// Warm checksum cache and sidecar digest cache.
	warmReq := httptest.NewRequest(http.MethodGet, "/status", nil)
	warmW := httptest.NewRecorder()
	server.ServeHTTP(warmW, warmReq)
	if hashCalls.Load() != 1 {
		b.Fatalf("expected 1 warmup hash call, got %d", hashCalls.Load())
	}

	b.ResetTimer()
	b.RunParallel(func(pb *testing.PB) {
		for pb.Next() {
			req := httptest.NewRequest(http.MethodGet, "/status", nil)
			w := httptest.NewRecorder()
			server.ServeHTTP(w, req)
		}
	})
	b.StopTimer()

	if got := hashCalls.Load(); got != 1 {
		b.Fatalf("expected warm benchmark to perform 0 additional hashes (total 1), got %d", got)
	}
}
