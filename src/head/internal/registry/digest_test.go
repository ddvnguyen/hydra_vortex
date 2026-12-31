package registry

import (
	"archive/tar"
	"bytes"
	"io"
	"log/slog"
	"net/http/httptest"
	"net/url"
	"os"
	"path/filepath"
	"sync"
	"testing"

	"github.com/google/go-containerregistry/pkg/crane"
	ociregistry "github.com/google/go-containerregistry/pkg/registry"
	"github.com/google/go-containerregistry/pkg/v1/empty"
	"github.com/google/go-containerregistry/pkg/v1/mutate"
	"github.com/google/go-containerregistry/pkg/v1/tarball"
)

func newTestManager() *Manager {
	return NewManager(slog.New(slog.NewTextHandler(io.Discard, nil)), t_tempCache())
}

func t_tempCache() string { return filepath.Join(os.TempDir(), "hydra-registry-cache-test") }

// ResolveDigest must survive a process restart that skipped the pull. Without
// the sidecar fallback, /status reports an empty pulled_digest and deploy-time
// digest verification fails against a perfectly healthy node.
func TestResolveDigest(t *testing.T) {
	const source = "ghcr.io/ddvnguyen/llama-server:sm60-llama-server-latest"
	const digest = "sha256:30092e047989db36a24d7b8f74fd4126e8109a05f7db88414f6d20a8551da58b"

	t.Run("prefers in-process pull over sidecar", func(t *testing.T) {
		dest := filepath.Join(t.TempDir(), "llama-server")
		if err := RecordDigest(dest, "sha256:stale"); err != nil {
			t.Fatalf("RecordDigest: %v", err)
		}
		m := newTestManager()
		m.pulledDigest[source] = digest

		if got := m.ResolveDigest(source, dest); got != digest {
			t.Errorf("got %q, want in-process digest %q", got, digest)
		}
	})

	t.Run("falls back to sidecar when pull was skipped", func(t *testing.T) {
		dest := filepath.Join(t.TempDir(), "llama-server")
		if err := RecordDigest(dest, digest); err != nil {
			t.Fatalf("RecordDigest: %v", err)
		}
		m := newTestManager() // no in-process pull, as after a restart

		if got := m.ResolveDigest(source, dest); got != digest {
			t.Errorf("got %q, want sidecar digest %q", got, digest)
		}
	})

	t.Run("tolerates trailing newline in sidecar", func(t *testing.T) {
		dest := filepath.Join(t.TempDir(), "llama-server")
		if err := os.WriteFile(DigestSidecarPath(dest), []byte(digest+"\n"), 0o644); err != nil {
			t.Fatalf("write sidecar: %v", err)
		}
		if got := newTestManager().ResolveDigest(source, dest); got != digest {
			t.Errorf("got %q, want %q", got, digest)
		}
	})

	t.Run("empty when neither source is available", func(t *testing.T) {
		dest := filepath.Join(t.TempDir(), "llama-server")
		if got := newTestManager().ResolveDigest(source, dest); got != "" {
			t.Errorf("got %q, want empty", got)
		}
	})

	t.Run("empty destination does not panic", func(t *testing.T) {
		if got := newTestManager().ResolveDigest(source, ""); got != "" {
			t.Errorf("got %q, want empty", got)
		}
	})
}

func TestDigestSidecarPath(t *testing.T) {
	if got, want := DigestSidecarPath("/llama/bin/llama-engine"), "/llama/bin/llama-engine.digest"; got != want {
		t.Errorf("got %q, want %q", got, want)
	}
}

func TestResolveDigestCachesSidecarAndReflectsPullBinary(t *testing.T) {
	const sidecarDigest = "sha256:30092e047989db36a24d7b8f74fd4126e8109a05f7db88414f6d20a8551da58b"

	t.Run("caches sidecar digest in memory and avoids repeat disk reads", func(t *testing.T) {
		const source = "ghcr.io/ddvnguyen/llama-server:cached"
		dest := filepath.Join(t.TempDir(), "llama-server")
		if err := RecordDigest(dest, sidecarDigest); err != nil {
			t.Fatalf("RecordDigest: %v", err)
		}
		m := newTestManager()

		if got := m.ResolveDigest(source, dest); got != sidecarDigest {
			t.Fatalf("first ResolveDigest = %q, want %q", got, sidecarDigest)
		}

		// Remove the sidecar from disk; subsequent calls must still resolve from memory.
		if err := os.Remove(DigestSidecarPath(dest)); err != nil {
			t.Fatalf("remove sidecar: %v", err)
		}
		if got := m.ResolveDigest(source, dest); got != sidecarDigest {
			t.Fatalf("ResolveDigest after sidecar removal = %q, want %q", got, sidecarDigest)
		}
		if got := m.PulledBinaryInfo(source); got != sidecarDigest {
			t.Fatalf("PulledBinaryInfo = %q, want %q", got, sidecarDigest)
		}
	})

	t.Run("does not cache missing or empty sidecar", func(t *testing.T) {
		const source = "ghcr.io/ddvnguyen/llama-server:empty"
		dest := filepath.Join(t.TempDir(), "llama-server")
		m := newTestManager()

		// Missing sidecar -> empty, not cached.
		if got := m.ResolveDigest(source, dest); got != "" {
			t.Fatalf("missing sidecar: got %q, want empty", got)
		}
		// Whitespace-only sidecar -> empty, not cached.
		if err := os.WriteFile(DigestSidecarPath(dest), []byte("  \n\t "), 0o644); err != nil {
			t.Fatalf("write empty sidecar: %v", err)
		}
		if got := m.ResolveDigest(source, dest); got != "" {
			t.Fatalf("empty sidecar: got %q, want empty", got)
		}
		// Writing a valid sidecar later must still resolve and then cache.
		if err := RecordDigest(dest, sidecarDigest); err != nil {
			t.Fatalf("RecordDigest: %v", err)
		}
		if got := m.ResolveDigest(source, dest); got != sidecarDigest {
			t.Fatalf("after valid sidecar write: got %q, want %q", got, sidecarDigest)
		}
	})

	t.Run("empty source does not cache under empty key", func(t *testing.T) {
		dest := filepath.Join(t.TempDir(), "llama-server")
		if err := RecordDigest(dest, sidecarDigest); err != nil {
			t.Fatalf("RecordDigest: %v", err)
		}
		m := newTestManager()
		if got := m.ResolveDigest("", dest); got != sidecarDigest {
			t.Fatalf("ResolveDigest empty source = %q, want %q", got, sidecarDigest)
		}
		if got := m.PulledBinaryInfo(""); got != "" {
			t.Fatalf("expected empty source not to be cached, got %q", got)
		}
	})

	t.Run("concurrent ResolveDigest calls are race-free", func(t *testing.T) {
		const source = "ghcr.io/ddvnguyen/llama-server:concurrent"
		dest := filepath.Join(t.TempDir(), "llama-server")
		if err := RecordDigest(dest, sidecarDigest); err != nil {
			t.Fatalf("RecordDigest: %v", err)
		}
		m := newTestManager()

		var wg sync.WaitGroup
		for i := 0; i < 32; i++ {
			wg.Add(1)
			go func() {
				defer wg.Done()
				if got := m.ResolveDigest(source, dest); got != sidecarDigest {
					t.Errorf("concurrent ResolveDigest = %q, want %q", got, sidecarDigest)
				}
			}()
		}
		wg.Wait()
	})

	t.Run("reflects updates from PullBinary", func(t *testing.T) {
		srv := httptest.NewServer(ociregistry.New())
		defer srv.Close()

		u, err := url.Parse(srv.URL)
		if err != nil {
			t.Fatalf("parse registry url: %v", err)
		}
		source := u.Host + "/ddvnguyen/llama-server:v2"

		// Build a minimal single-file OCI image containing llama-server.
		var tarBuf bytes.Buffer
		tw := tar.NewWriter(&tarBuf)
		body := []byte("#!/bin/sh\necho v2\n")
		if err := tw.WriteHeader(&tar.Header{
			Name:     "usr/local/bin/llama-server",
			Mode:     0o755,
			Size:     int64(len(body)),
			Typeflag: tar.TypeReg,
		}); err != nil {
			t.Fatalf("tar header: %v", err)
		}
		if _, err := tw.Write(body); err != nil {
			t.Fatalf("tar write: %v", err)
		}
		if err := tw.Close(); err != nil {
			t.Fatalf("tar close: %v", err)
		}
		tarBytes := tarBuf.Bytes()
		layer, err := tarball.LayerFromOpener(func() (io.ReadCloser, error) {
			return io.NopCloser(bytes.NewReader(tarBytes)), nil
		})
		if err != nil {
			t.Fatalf("LayerFromOpener: %v", err)
		}
		img, err := mutate.AppendLayers(empty.Image, layer)
		if err != nil {
			t.Fatalf("AppendLayers: %v", err)
		}
		wantPulledDigest, err := img.Digest()
		if err != nil {
			t.Fatalf("img.Digest: %v", err)
		}
		if err := crane.Push(img, source); err != nil {
			t.Fatalf("crane.Push: %v", err)
		}

		tmpDir := t.TempDir()
		dest := filepath.Join(tmpDir, "llama-server")
		// Seed an older sidecar digest and cache it via ResolveDigest.
		if err := RecordDigest(dest, sidecarDigest); err != nil {
			t.Fatalf("RecordDigest: %v", err)
		}
		m := NewManager(slog.New(slog.NewTextHandler(io.Discard, nil)), tmpDir)
		if got := m.ResolveDigest(source, dest); got != sidecarDigest {
			t.Fatalf("initial ResolveDigest = %q, want %q", got, sidecarDigest)
		}

		// Now PullBinary updates both in-memory pulledDigest and the sidecar.
		if err := m.PullBinary(source, dest, "", "", "llama-server"); err != nil {
			t.Fatalf("PullBinary: %v", err)
		}
		if got := m.ResolveDigest(source, dest); got != wantPulledDigest.String() {
			t.Fatalf("ResolveDigest after PullBinary = %q, want %q", got, wantPulledDigest.String())
		}
	})
}
