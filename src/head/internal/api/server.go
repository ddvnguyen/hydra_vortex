package api

import (
	"crypto/subtle"
	"encoding/json"
	"fmt"
	"log/slog"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"time"

	"golang.org/x/sync/singleflight"

	"github.com/ddvnguyen/hydra_vortex/hydra-head/internal/config"
	"github.com/ddvnguyen/hydra_vortex/hydra-head/internal/process"
	"github.com/ddvnguyen/hydra_vortex/hydra-head/internal/registry"
)

type checksumCache struct {
	path     string
	mtime    time.Time
	size     int64
	checksum string
}

type Server struct {
	cfg           *config.Config
	manager       *process.Manager
	registry      *registry.Manager
	logger        *slog.Logger
	mux           *http.ServeMux
	authToken     string // shared secret for API authentication
	checksumMu    sync.RWMutex
	checksumCache map[string]*checksumCache // keyed by binary name
	checksumSF    singleflight.Group
	computeHash   func(string) (string, error)
}

func NewServer(cfg *config.Config, manager *process.Manager, regMgr *registry.Manager, logger *slog.Logger, authToken string) *Server {
	return newServer(cfg, manager, regMgr, logger, authToken, registry.ComputeChecksum, true)
}

func newServer(cfg *config.Config, manager *process.Manager, regMgr *registry.Manager, logger *slog.Logger, authToken string, computeHash func(string) (string, error), prewarm bool) *Server {
	if computeHash == nil {
		computeHash = registry.ComputeChecksum
	}
	s := &Server{
		cfg:           cfg,
		manager:       manager,
		registry:      regMgr,
		logger:        logger,
		mux:           http.NewServeMux(),
		authToken:     authToken,
		checksumCache: make(map[string]*checksumCache),
		computeHash:   computeHash,
	}

	// Read-only endpoints (no auth required)
	s.mux.HandleFunc("/status", s.handleStatus)
	s.mux.HandleFunc("/health", s.handleHealth)
	s.mux.HandleFunc("/config", s.handleConfig)

	// Write endpoints (auth required)
	s.mux.HandleFunc("/restart", s.requireAuth(s.handleRestart))
	s.mux.HandleFunc("/update", s.requireAuth(s.handleUpdate))

	if prewarm {
		s.prewarmChecksums()
	}

	return s
}

func (s *Server) prewarmChecksums() {
	if s.cfg == nil || len(s.cfg.Binaries) == 0 {
		return
	}
	type target struct {
		name string
		dest string
	}
	targets := make([]target, 0, len(s.cfg.Binaries))
	for name, spec := range s.cfg.Binaries {
		if spec.Dest != "" {
			targets = append(targets, target{name: name, dest: spec.Dest})
		}
	}
	if len(targets) == 0 {
		return
	}
	go func() {
		for _, t := range targets {
			s.getOnDiskChecksum(t.name, t.dest)
		}
	}()
}

// getOnDiskChecksum returns the cached SHA-256 checksum for a binary on disk,
// computing and caching it on miss while deduplicating concurrent computations
// via singleflight. Returns "" without caching if the file is missing or hashing fails.
func (s *Server) getOnDiskChecksum(name, path string) string {
	if path == "" {
		return ""
	}
	fi, err := os.Stat(path)
	if err != nil {
		return ""
	}
	mtime := fi.ModTime()
	size := fi.Size()

	s.checksumMu.RLock()
	if cc, ok := s.checksumCache[name]; ok && cc.path == path && cc.mtime.Equal(mtime) && cc.size == size {
		checksum := cc.checksum
		s.checksumMu.RUnlock()
		return checksum
	}
	s.checksumMu.RUnlock()

	sfKey := fmt.Sprintf("%s\x00%s\x00%d\x00%d", name, path, mtime.UnixNano(), size)
	v, err, _ := s.checksumSF.Do(sfKey, func() (any, error) {
		s.checksumMu.RLock()
		if cc, ok := s.checksumCache[name]; ok && cc.path == path && cc.mtime.Equal(mtime) && cc.size == size {
			checksum := cc.checksum
			s.checksumMu.RUnlock()
			return checksum, nil
		}
		s.checksumMu.RUnlock()

		hashFn := s.computeHash
		if hashFn == nil {
			hashFn = registry.ComputeChecksum
		}
		checksum, csErr := hashFn(path)
		if csErr != nil {
			return "", csErr
		}

		s.checksumMu.Lock()
		s.checksumCache[name] = &checksumCache{
			path:     path,
			mtime:    mtime,
			size:     size,
			checksum: checksum,
		}
		s.checksumMu.Unlock()
		return checksum, nil
	})
	if err != nil {
		return ""
	}
	return v.(string)
}

// requireAuth wraps a handler with token authentication
func (s *Server) requireAuth(next http.HandlerFunc) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		// Fail-closed: if no token configured, deny access
		if s.authToken == "" {
			http.Error(w, "authentication not configured", http.StatusUnauthorized)
			return
		}

		// Check Authorization header
		auth := r.Header.Get("Authorization")
		if auth == "" {
			http.Error(w, "authorization required", http.StatusUnauthorized)
			return
		}

		// Expect "Bearer <token>"
		if !strings.HasPrefix(auth, "Bearer ") {
			http.Error(w, "invalid authorization format", http.StatusUnauthorized)
			return
		}

		token := strings.TrimPrefix(auth, "Bearer ")
		
		// Timing-safe comparison to prevent timing attacks
		if subtle.ConstantTimeCompare([]byte(token), []byte(s.authToken)) != 1 {
			http.Error(w, "invalid token", http.StatusUnauthorized)
			return
		}

		next(w, r)
	}
}

func (s *Server) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	s.mux.ServeHTTP(w, r)
}

func (s *Server) handleStatus(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodGet {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}

	processes := s.manager.GetAllProcessInfo()

	// Build binary provenance map: source → on-disk checksum + pulled digest
	type binaryInfo struct {
		Source          string `json:"source"`
		Dest            string `json:"dest"`
		ImageDigest     string `json:"image_digest,omitempty"`
		OnDiskChecksum  string `json:"on_disk_checksum,omitempty"`
		PulledDigest    string `json:"pulled_digest,omitempty"`
	}
	binaries := make(map[string]binaryInfo)
	for name, spec := range s.cfg.Binaries {
		info := binaryInfo{
			Source:      spec.Source,
			Dest:        spec.Dest,
			ImageDigest: spec.ImageDigest,
		}
		// Compute on-disk checksum if binary exists (cached by path/mtime/size)
		if spec.Dest != "" {
			info.OnDiskChecksum = s.getOnDiskChecksum(name, spec.Dest)
		}
		// Resolved digest: this process's pull if there was one, else the
		// sidecar recorded beside the binary. The fallback matters because a
		// skipped pull (checksum match, or restart with the binary already in
		// place) leaves the in-memory map empty, which would otherwise make
		// deploy-time digest verification fail on a perfectly healthy node.
		if s.registry != nil {
			info.PulledDigest = s.registry.ResolveDigest(spec.Source, spec.Dest)
		}
		binaries[name] = info
	}

	response := struct {
		Processes map[string]*process.ProcessInfo `json:"processes"`
		Health    struct {
			Mode    string `json:"mode"`
			Healthy bool   `json:"healthy"`
			Ready   bool   `json:"ready"`
		} `json:"health"`
		Binaries map[string]binaryInfo `json:"binaries,omitempty"`
	}{
		Processes: processes,
		Binaries:  binaries,
	}

	// Readiness is event-driven from the llama-engine stdout sentinel (see
	// process.Manager). The head never HTTP-polls llama; /status reflects
	// what the parent actually knows from the child's own output + exit
	// events. If llama is not (yet) ready, report 503 so wait-for-head.sh
	// and the deploy gate genuinely wait for real readiness.
	if llamaInfo, ok := processes["llama"]; ok {
		response.Health.Mode = string(llamaInfo.State)
		response.Health.Ready = llamaInfo.Ready
		response.Health.Healthy = llamaInfo.Ready && isActive(llamaInfo.State)
	} else {
		response.Health.Mode = "no-llama"
		response.Health.Ready = false
		response.Health.Healthy = false
	}

	w.Header().Set("Content-Type", "application/json")
	if !response.Health.Healthy {
		w.WriteHeader(http.StatusServiceUnavailable)
	}
	json.NewEncoder(w).Encode(response)
}

// isActive reports whether a process state means "alive and supervised".
func isActive(s process.State) bool {
	return s == process.StateRunning || s == process.StateReady || s == process.StateSuspect
}

func (s *Server) handleConfig(w http.ResponseWriter, r *http.Request) {
	switch r.Method {
	case http.MethodGet:
		w.Header().Set("Content-Type", "application/json")
		json.NewEncoder(w).Encode(s.cfg)

	case http.MethodPut:
		http.Error(w, "config update not implemented yet", http.StatusNotImplemented)

	default:
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
	}
}

func (s *Server) handleRestart(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}

	name := r.URL.Query().Get("name")
	if name == "" || name == "llama" {
		if err := s.manager.RestartLlama(); err != nil {
			s.logger.Error("restart failed", "name", "llama", "error", err)
			http.Error(w, err.Error(), http.StatusInternalServerError)
			return
		}
		w.Header().Set("Content-Type", "application/json")
		json.NewEncoder(w).Encode(map[string]string{"status": "restarted", "name": "llama"})
		return
	}

	if err := s.manager.RestartService(name); err != nil {
		s.logger.Error("restart failed", "name", name, "error", err)
		http.Error(w, err.Error(), http.StatusInternalServerError)
		return
	}

	w.Header().Set("Content-Type", "application/json")
	json.NewEncoder(w).Encode(map[string]string{"status": "restarted", "name": name})
}

func (s *Server) handleHealth(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodGet {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}

	// /health is the liveness endpoint used by the pod healthcheck
	// (curl -f http://localhost:9700/health) and the deploy scripts. It
	// returns 200 while the head API is up; readiness (llama actually
	// serving) is reported in the body and is the real gate on /status.
	// Keeping /health 200-on-liveness avoids the pod healthcheck flapping
	// during model load (RTX ~30s boot-resident load is longer than the
	// health-start-period).
	response := struct {
		Status  string `json:"status"`
		Node    string `json:"node"`
		Healthy bool   `json:"healthy"`
		Ready   bool   `json:"ready"`
	}{
		Status:  "ok",
		Node:    s.cfg.Node.Name,
		Healthy: true,
		Ready:   false,
	}

	if info, err := s.manager.GetProcessInfo("llama"); err == nil {
		response.Ready = info.Ready
	}

	w.Header().Set("Content-Type", "application/json")
	json.NewEncoder(w).Encode(response)
}

func (s *Server) handleUpdate(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}

	if s.registry == nil {
		http.Error(w, "registry manager not configured", http.StatusInternalServerError)
		return
	}

	var req struct {
		Name           string `json:"name"`
		Source         string `json:"source"`
		ImageDigest    string `json:"image_digest"`    // OCI image manifest digest
		BinaryChecksum string `json:"binary_checksum"` // SHA256 of the extracted binary
		Binary         string `json:"binary"`
		Dest           string `json:"dest"`
	}

	if err := json.NewDecoder(r.Body).Decode(&req); err != nil {
		http.Error(w, "invalid request body: "+err.Error(), http.StatusBadRequest)
		return
	}

	if req.Name == "" || req.Source == "" {
		http.Error(w, "name and source are required", http.StatusBadRequest)
		return
	}

	// Get binary config from config or use request values
	spec, exists := s.cfg.Binaries[req.Name]
	if !exists {
		// Create a new spec from request
		spec = config.BinaryConfig{
			Source:         req.Source,
			ImageDigest:    req.ImageDigest,
			BinaryChecksum: req.BinaryChecksum,
			Binary:         req.Binary,
			Dest:           req.Dest,
		}
	} else {
		// Override with request values if provided
		if req.Source != "" {
			spec.Source = req.Source
		}
		if req.ImageDigest != "" {
			spec.ImageDigest = req.ImageDigest
		}
		if req.BinaryChecksum != "" {
			spec.BinaryChecksum = req.BinaryChecksum
		}
		if req.Binary != "" {
			spec.Binary = req.Binary
		}
		if req.Dest != "" {
			spec.Dest = req.Dest
		}
	}

	dest := spec.Dest
	if dest == "" {
		dest = "/opt/hydra/bin/" + req.Name
	}

	// Validate destination path - must be under allowed directories
	if !s.isPathAllowed(dest) {
		http.Error(w, "destination path not allowed", http.StatusBadRequest)
		return
	}

	binaryName := spec.Binary
	if binaryName == "" {
		binaryName = req.Name
	}

	s.logger.Info("updating binary", "name", req.Name, "source", spec.Source)

	if err := s.registry.PullBinary(spec.Source, dest, spec.ImageDigest, spec.BinaryChecksum, binaryName); err != nil {
		s.logger.Error("failed to update binary", "name", req.Name, "error", err)
		http.Error(w, "failed to update binary: "+err.Error(), http.StatusInternalServerError)
		return
	}

	// Refresh the on-disk checksum cache for the updated binary.
	s.getOnDiskChecksum(req.Name, dest)

	w.Header().Set("Content-Type", "application/json")
	json.NewEncoder(w).Encode(map[string]string{
		"status":  "updated",
		"name":    req.Name,
		"dest":    dest,
		"message": "Binary updated successfully. Restart llama-server to use the new version.",
	})
}

// isPathAllowed checks if the destination path is within allowed directories
func (s *Server) isPathAllowed(path string) bool {
	// Clean the path to resolve any .. or . components
	cleanPath := filepath.Clean(path)
	
	// Reject paths that still contain .. after cleaning (shouldn't happen, but be safe)
	if strings.Contains(cleanPath, "..") {
		return false
	}

	// Allowlist of allowed directories for binary updates
	allowedDirs := []string{
		"/opt/hydra/bin",
		"/usr/local/bin",
		"/home/hydra/bin",
	}

	for _, dir := range allowedDirs {
		cleanDir := filepath.Clean(dir)
		if strings.HasPrefix(cleanPath, cleanDir+"/") || cleanPath == cleanDir {
			return true
		}
	}
	return false
}
