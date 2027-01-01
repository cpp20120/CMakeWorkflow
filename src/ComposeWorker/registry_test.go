package main

import (
	"bytes"
	"context"
	"crypto/rand"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"golang.org/x/crypto/bcrypt"
)

// A real private registry with one disposable credential and an isolated Docker CLI config.
// This integration test never uses or modifies the operator's login and runs only in the live CI job.
func TestPrivateRegistry(t *testing.T) {
	executable := os.Getenv("CMWF_TEST_HOST_EXE")
	daemon := os.Getenv("CMWF_TEST_DOCKER_ID")
	if executable == "" || daemon == "" {
		t.Skip("requires published Linux Host and Docker socket")
	}
	ctx, cancel := context.WithTimeout(t.Context(), 3*time.Minute)
	defer cancel()
	dir := t.TempDir()
	config := filepath.Join(dir, "docker-config")
	if err := os.Mkdir(config, 0700); err != nil {
		t.Fatal(err)
	}
	t.Setenv("DOCKER_CONFIG", config)
	t.Setenv("DOCKER_HOST", "unix:///var/run/docker.sock")
	t.Setenv("DOCKER_CONTEXT", "")
	t.Setenv("CMWF_DOCKER_PULL_BINDING", "")
	var entropy [16]byte
	if _, err := rand.Read(entropy[:]); err != nil {
		t.Fatal(err)
	}
	secret := hex.EncodeToString(entropy[:])
	user := "cmwf-fixture"
	hashed, err := bcrypt.GenerateFromPassword([]byte(secret), bcrypt.MinCost)
	if err != nil {
		t.Fatal(err)
	}
	authDir := filepath.Join(dir, "registry-auth")
	if err = os.Mkdir(authDir, 0700); err != nil {
		t.Fatal(err)
	}
	if err = os.WriteFile(filepath.Join(authDir, "htpasswd"), append([]byte(user+":"), append(hashed, '\n')...), 0600); err != nil {
		t.Fatal(err)
	}
	docker := func(args ...string) string {
		t.Helper()
		// docker run can emit image-pull progress on stderr; only stdout contains the container ID.
		out, e := exec.CommandContext(ctx, "docker", args...).Output()
		if e != nil {
			t.Fatalf("Docker %s failed: %v", args[0], e)
		} // Never print credentials or daemon response payload.
		return strings.TrimSpace(string(out))
	}
	id := docker("run", "--detach", "--publish", "127.0.0.1::5000", "--volume", authDir+":/auth:ro", "--env", "REGISTRY_AUTH=htpasswd", "--env", "REGISTRY_AUTH_HTPASSWD_REALM=cmwf-test", "--env", "REGISTRY_AUTH_HTPASSWD_PATH=/auth/htpasswd", "registry:2")
	t.Cleanup(func() { _ = exec.Command("docker", "rm", "-f", id).Run() })
	registry := docker("port", id, "5000/tcp")
	for {
		req, e := http.NewRequestWithContext(ctx, "GET", "http://"+registry+"/v2/", nil)
		if e != nil {
			t.Fatal(e)
		}
		response, e := http.DefaultClient.Do(req)
		if e == nil {
			_ = response.Body.Close()
			if response.StatusCode == http.StatusUnauthorized {
				break
			}
		}
		select {
		case <-ctx.Done():
			t.Fatal("private registry readiness timed out")
		case <-time.After(100 * time.Millisecond):
		}
	}
	login := exec.CommandContext(ctx, "docker", "login", registry, "--username", user, "--password-stdin")
	login.Stdin = strings.NewReader(secret + "\n")
	if err = login.Run(); err != nil {
		t.Fatal("isolated registry login failed")
	}
	image := registry + "/cmwf-fixture:qualification"
	docker("tag", "busybox:1.37", image)
	t.Cleanup(func() { _ = exec.Command("docker", "image", "rm", image).Run() })
	docker("push", image)
	docker("image", "rm", image)
	workspace := filepath.Join(dir, "workspace")
	if err = os.Mkdir(workspace, 0700); err != nil {
		t.Fatal(err)
	}
	host := func(expect bool, args ...string) {
		t.Helper()
		out, e := exec.CommandContext(ctx, executable, args...).CombinedOutput()
		if bytes.Contains(out, []byte(secret)) {
			t.Fatal("private registry credential leaked")
		}
		if (e == nil) != expect {
			t.Fatalf("unexpected Host result for %s: %v", args[0], e)
		}
	}
	host(true, "workflow", "init", workspace)
	manifest := filepath.Join(workspace, "pull.json")
	payload := fmt.Sprintf(`{"schemaVersion":1,"domain":"process","nodes":[{"id":"pull","docker":{"kind":"ImagePull","backend":"EngineHttp","endpoint":"unix:///var/run/docker.sock","daemonId":%q,"image":%q}}]}`, daemon, image)
	if err = os.WriteFile(manifest, []byte(payload), 0600); err != nil {
		t.Fatal(err)
	}
	// The daemon must not silently use the controller's CLI login or an unrelated binding.
	host(false, "workflow", "docker", "run", workspace, manifest, filepath.Join(workspace, "unauthorized"), "registry-unauthorized")
	credentials, err := json.Marshal(map[string]string{"username": user, "password": secret, "serveraddress": registry})
	if err != nil {
		t.Fatal(err)
	}
	encoded := base64.URLEncoding.EncodeToString(credentials)
	binding := filepath.Join(dir, "pull-binding.json")
	setBinding := func(daemonID string) {
		t.Helper()
		data, e := json.Marshal(map[string]string{"Endpoint": "unix:///var/run/docker.sock", "DaemonId": daemonID, "Registry": registry, "Auth": encoded})
		if e != nil {
			t.Fatal(e)
		}
		if e = os.WriteFile(binding, data, 0600); e != nil {
			t.Fatal(e)
		}
		t.Setenv("CMWF_DOCKER_PULL_BINDING", binding)
	}
	setBinding("wrong-daemon")
	host(false, "workflow", "docker", "run", workspace, manifest, filepath.Join(workspace, "wrong"), "registry-wrong")
	setBinding(daemon)
	host(true, "workflow", "docker", "run", workspace, manifest, filepath.Join(workspace, "authorized"), "registry-authorized")
	if id := docker("image", "inspect", "--format", "{{.Id}}", image); !strings.HasPrefix(id, "sha256:") {
		t.Fatal("private image identity unavailable")
	}
	if err = os.WriteFile(filepath.Join(workspace, "compose.yaml"), []byte("services:\n  probe:\n    image: "+image+"\n"), 0600); err != nil {
		t.Fatal(err)
	}
	compose := filepath.Join(workspace, "compose.json")
	if err = os.WriteFile(compose, []byte(fmt.Sprintf(`{"schemaVersion":1,"domain":"process","nodes":[{"id":"pull","docker":{"kind":"ComposePull","compose":{},"endpoint":"unix:///var/run/docker.sock","daemonId":%q}}]}`, daemon)), 0600); err != nil {
		t.Fatal(err)
	}
	t.Setenv("DOCKER_CONFIG", filepath.Join(dir, "empty"))
	t.Setenv("CMWF_COMPOSE_DOCKER_CONFIG", config)
	t.Setenv("CMWF_COMPOSE_ENDPOINT", "unix:///var/run/docker.sock")
	t.Setenv("CMWF_COMPOSE_DAEMON_ID", "wrong")
	host(false, "workflow", "docker", "run", workspace, compose, filepath.Join(workspace, "bad-binding"), "compose-wrong")
	t.Setenv("CMWF_COMPOSE_DAEMON_ID", daemon)
	host(true, "workflow", "docker", "run", workspace, compose, filepath.Join(workspace, "compose-result"), "compose-authorized")
	if err = filepath.WalkDir(workspace, func(path string, d os.DirEntry, e error) error {
		if e != nil || d.IsDir() {
			return e
		}
		if strings.HasSuffix(path, ".log") || strings.HasSuffix(path, ".json") {
			content, e := os.ReadFile(path)
			if e != nil {
				return e
			}
			if bytes.Contains(content, []byte(secret)) || bytes.Contains(content, []byte(encoded)) || bytes.Contains(content, []byte(base64.StdEncoding.EncodeToString([]byte(user+":"+secret)))) {
				return fmt.Errorf("credential escaped into result")
			}
		}
		return nil
	}); err != nil {
		t.Fatal(err)
	}
}
