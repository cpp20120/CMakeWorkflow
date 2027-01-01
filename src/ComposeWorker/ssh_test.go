package main

import (
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net"
	"os"
	"os/exec"
	"os/user"
	"path/filepath"
	"regexp"
	"strings"
	"testing"
	"time"
)

// A fresh SSH.NET connection for each request. The test server accepts only
// the ephemeral key and only permits the bridge for this private Host.
func TestSSHReconnect(t *testing.T) {
	for _, backend := range []string{"Cli", "ComposeWorker"} {
		t.Run(backend, func(t *testing.T) { sshReconnect(t, backend) })
	}
}

func sshReconnect(t *testing.T, backend string) {
	executable := os.Getenv("CMWF_TEST_HOST_EXE")
	daemon := os.Getenv("CMWF_TEST_DOCKER_ID")
	sshd := os.Getenv("CMWF_TEST_SSHD")
	if sshd == "" || daemon == "" || executable == "" {
		t.Skip("requires a user-mode sshd and a provisioned Host")
	}
	if os.Geteuid() == 0 {
		t.Fatal("use a non-root test account")
	}
	ctx, cancel := context.WithTimeout(t.Context(), 2*time.Minute)
	defer cancel()
	account, err := user.Current()
	if err != nil {
		t.Fatal(err)
	}
	// OpenSSH checks the permissions of all ancestors of AuthorizedKeysFile.
	dir, err := os.MkdirTemp(account.HomeDir, ".cw-ssh-")
	if err != nil {
		t.Fatal(err)
	}
	defer os.RemoveAll(dir)
	workspace := filepath.Join(dir, "remote")
	socket := filepath.Join(dir, "host.sock")
	dotnet := os.Getenv("DOTNET_ROOT")
	for _, s := range []string{executable, dir, account.Username, dotnet} {
		if !regexp.MustCompile(`^[a-zA-Z0-9/_.-]+$`).MatchString(s) {
			t.Fatal("unsupported test path")
		}
	}
	if err := os.Mkdir(workspace, 0700); err != nil {
		t.Fatal(err)
	}
	write := func(name, content string) {
		if err := os.WriteFile(name, []byte(content), 0600); err != nil {
			t.Fatal(err)
		}
	}
	run := func(exe string, args ...string) []byte {
		t.Helper()
		cmd := exec.CommandContext(ctx, exe, args...)
		cmd.Stderr = os.Stderr
		output, err := cmd.Output()
		if err != nil && !(len(args) > 1 && args[1] == "docker-cleanup" && cmd.ProcessState != nil && cmd.ProcessState.ExitCode() == 4) {
			if len(args) > 1 && args[0] == "remote" {
				t.Fatalf("%s remote %s: %v", exe, args[1], err)
			}
			t.Fatalf("%s %s: %v", exe, args[0], err)
		}
		return output
	}
	start := func(exe string, args ...string) func() {
		cmd := exec.CommandContext(ctx, exe, args...)
		cmd.Stderr = io.Discard
		if e := cmd.Start(); e != nil {
			t.Fatal(e)
		}
		return func() { _ = cmd.Process.Kill(); _ = cmd.Wait() }
	}
	hostkey := filepath.Join(dir, "host")
	key := filepath.Join(dir, "client")
	for _, name := range []string{hostkey, key} {
		run("ssh-keygen", "-q", "-N", "", "-t", "ed25519", "-f", name)
	}
	pin := strings.Fields(string(run("ssh-keygen", "-lf", hostkey+".pub")))[1]
	listener, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	port := fmt.Sprint(listener.Addr().(*net.TCPAddr).Port)
	_ = listener.Close()
	config := filepath.Join(dir, "sshd_config")
	write(config, fmt.Sprintf("ListenAddress 127.0.0.1\nPort %s\nHostKey %s\nPidFile %s/pid\nAuthorizedKeysFile %s.pub\nAllowUsers %s\nPermitRootLogin no\nAuthenticationMethods publickey\nPasswordAuthentication no\nDisableForwarding yes\nPermitTTY no\nSetEnv DOTNET_ROOT=%s\nForceCommand %s host bridge --stdio --endpoint %s\n", port, hostkey, dir, key, account.Username, dotnet, executable, socket))
	run(executable, "workflow", "init", workspace)
	stopHost := start(executable, "host", "serve", "--endpoint", socket)
	defer func() { stopHost() }()
	defer start(sshd, "-D", "-e", "-f", config)()
	wait := func(path string) {
		deadline := time.Now().Add(45 * time.Second)
		for time.Now().Before(deadline) {
			if _, err := os.Stat(path); err == nil {
				return
			}
			time.Sleep(100 * time.Millisecond)
		}
		t.Fatalf("did not observe %s", filepath.Base(path))
	}
	wait(socket)
	wait(filepath.Join(dir, "pid"))
	remote := func(action string, args ...string) []byte {
		base := []string{"remote", action, "--transport", "sshnet", "--host", "127.0.0.1", "--user", account.Username, "--key-file", key, "--port", port, "--host-key-sha256", pin, "--workspace", workspace, "--endpoint", socket, "--remote-executable", executable}
		return run(executable, append(base, args...)...)
	}
	// Build uses files that only exist on the Host, not beside the submitted graph.
	stage := filepath.Join(workspace, "staged")
	if err := os.Mkdir(stage, 0700); err != nil {
		t.Fatal(err)
	}
	write(filepath.Join(stage, "Dockerfile"), "FROM scratch\nCOPY input /input\n")
	write(filepath.Join(stage, "input"), "remote")
	image := fmt.Sprintf("cmwf-remote-test-%d:fixture", time.Now().UnixNano())
	write(filepath.Join(workspace, "build.yaml"), fmt.Sprintf("services:\n  app:\n    image: %s\n    build: ./staged\n", image))
	build := filepath.Join(dir, "build.json")
	write(build, fmt.Sprintf(`{"schemaVersion":1,"domain":"process","nodes":[
      {"id":"build","docker":{"kind":"ComposeBuild","compose":{"files":["build.yaml"]},"backend":%q,"endpoint":"unix:///var/run/docker.sock","daemonId":%q}},
      {"id":"inspect","dependencies":["build"],"docker":{"kind":"ImageInspect","image":%q,"backend":"EngineHttp","endpoint":"unix:///var/run/docker.sock","daemonId":%q}}]}`, backend, daemon, image, daemon))
	remote("docker-start", "--request-id", "ssh-build", "--graph", build, "--results-dir", filepath.Join(workspace, "output-build"))
	for {
		var result struct{ State string }
		if err = json.Unmarshal(remote("find", "--request-id", "ssh-build"), &result); err != nil {
			t.Fatal(err)
		}
		if result.State == "succeeded" {
			break
		}
		if result.State == "failed" || result.State == "canceled" || result.State == "needs_attention" {
			t.Fatal(result.State)
		}
		time.Sleep(time.Second)
	}
	write(filepath.Join(workspace, "compose.yaml"), "services:\n  probe:\n    image: busybox:1.37\n    command: [sleep, '180']\n")
	graph := filepath.Join(dir, "local.json")
	write(graph, fmt.Sprintf(`{"schemaVersion":1,"domain":"process","nodes":[
 {"id":"up","docker":{"kind":"ComposeUp","compose":{},"backend":%q,"endpoint":"unix:///var/run/docker.sock","daemonId":%q,"cleanupOnExit":true}},
 {"id":"exec","dependencies":["up"],"docker":{"kind":"ComposeExec","compose":{},"backend":%q,"endpoint":"unix:///var/run/docker.sock","daemonId":%q,"service":"probe"},"arguments":["sleep","60"]}]}`, backend, daemon, backend, daemon))
	output := filepath.Join(workspace, "results")
	var receipt struct{ OperationID string }
	if err = json.Unmarshal(remote("docker-start", "--request-id", "ssh-test", "--graph", graph, "--results-dir", output), &receipt); err != nil || receipt.OperationID == "" {
		t.Fatal("missing operation")
	}
	wait(filepath.Join(output, "process_0001.stdout.log"))
	var recovery struct {
		Revision    int
		OperationID string
	}
	if err = json.Unmarshal(remote("inspect", "--operation", receipt.OperationID), &recovery); err != nil || recovery.OperationID != receipt.OperationID {
		t.Fatal("operation mismatch")
	}
	remote("cancel", "--operation", receipt.OperationID, "--revision", fmt.Sprint(recovery.Revision))
	for {
		var found struct{ State, OperationID string }
		if err = json.Unmarshal(remote("find", "--request-id", "ssh-test"), &found); err != nil || found.OperationID != receipt.OperationID {
			t.Fatal("lost ledger entry")
		}
		if found.State == "canceled" {
			break
		}
		if found.State == "failed" || found.State == "succeeded" {
			t.Fatal(found.State)
		}
		time.Sleep(500 * time.Millisecond)
	}
	var rows []struct{ State string }
	if err = json.Unmarshal(remote("docker-cleanup", "--operation", receipt.OperationID), &rows); err != nil || len(rows) != 1 || rows[0].State != "completed" {
		t.Fatal("cleanup not verified")
	}

	// Lose the local alias to the daemon after startup. Do not touch the daemon socket itself.
	alias := filepath.Join(dir, "daemon.sock")
	if err = os.Symlink("/var/run/docker.sock", alias); err != nil {
		t.Fatal(err)
	}
	original, err := os.ReadFile(graph)
	if err != nil {
		t.Fatal(err)
	}
	write(graph, strings.ReplaceAll(string(original), "/var/run/docker.sock", alias))
	crashOutput := filepath.Join(workspace, "crash")
	var interrupted struct{ OperationID string }
	if err = json.Unmarshal(remote("docker-start", "--request-id", "ssh-crash", "--graph", graph, "--results-dir", crashOutput), &interrupted); err != nil || interrupted.OperationID == "" {
		t.Fatal("missing crash operation")
	}
	wait(filepath.Join(crashOutput, "process_0001.stdout.log"))
	stopHost()
	if err = os.Remove(alias); err != nil {
		t.Fatal(err)
	}
	if err = os.Remove(socket); err != nil && !os.IsNotExist(err) {
		t.Fatal(err)
	}
	stopHost = start(executable, "host", "serve", "--endpoint", socket)
	wait(socket)
	var found struct{ OperationID, State string }
	if err = json.Unmarshal(remote("find", "--request-id", "ssh-crash"), &found); err != nil || found.OperationID != interrupted.OperationID || found.State == "succeeded" {
		t.Fatal("unverified dispatch after restart")
	}
	observe := func(state string) {
		deadline := time.Now().Add(25 * time.Second)
		for time.Now().Before(deadline) {
			if err = json.Unmarshal(remote("docker-cleanup", "--operation", interrupted.OperationID), &rows); err != nil || len(rows) != 1 {
				t.Fatal("missing cleanup intent")
			}
			if rows[0].State == state {
				return
			}
			if rows[0].State == "completed" {
				t.Fatal("cleanup confirmed while disconnected")
			}
			time.Sleep(500 * time.Millisecond)
		}
		t.Fatalf("did not observe %s: %v", state, rows)
	}
	observe("unknown")
	if err = os.Symlink("/var/run/docker.sock", alias); err != nil {
		t.Fatal(err)
	}
	observe("completed")
}
