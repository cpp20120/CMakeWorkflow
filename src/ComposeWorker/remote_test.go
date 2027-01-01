package main

import (
	"bytes"
	"context"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/tls"
	"crypto/x509"
	"encoding/json"
	"encoding/pem"
	"fmt"
	"io"
	"math/big"
	"net"
	"net/http"
	"net/http/httptest"
	"net/http/httputil"
	"net/url"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"
)

// A mutually authenticated loopback gateway permits probes, a busybox pull and one test-owned network mutation.
func TestRemoteEngine(t *testing.T) {
	executable := os.Getenv("CMWF_TEST_HOST_EXE")
	daemon := os.Getenv("CMWF_TEST_DOCKER_ID")
	if executable == "" || daemon == "" {
		t.Skip("requires published Linux Host and Docker socket")
	}
	dir := t.TempDir()
	t.Chdir(dir)
	issue := func(serial int64, parent *x509.Certificate, signer *ecdsa.PrivateKey) (*x509.Certificate, *ecdsa.PrivateKey, []byte) {
		k, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
		if err != nil {
			t.Fatal(err)
		}
		c := &x509.Certificate{SerialNumber: big.NewInt(serial), NotBefore: time.Now().Add(-time.Minute), NotAfter: time.Now().Add(time.Hour), BasicConstraintsValid: true, KeyUsage: x509.KeyUsageDigitalSignature}
		c.Subject.CommonName = fmt.Sprintf("cmwf-test-%d", serial)
		if parent == nil {
			c.IsCA = true
			c.KeyUsage |= x509.KeyUsageCertSign
			parent = c
			signer = k
		} else if serial == 2 {
			c.ExtKeyUsage = []x509.ExtKeyUsage{x509.ExtKeyUsageServerAuth}
			c.IPAddresses = []net.IP{net.ParseIP("127.0.0.1")}
		} else {
			c.ExtKeyUsage = []x509.ExtKeyUsage{x509.ExtKeyUsageClientAuth}
		}
		raw, err := x509.CreateCertificate(rand.Reader, c, parent, &k.PublicKey, signer)
		if err != nil {
			t.Fatal(err)
		}
		parsed, err := x509.ParseCertificate(raw)
		if err != nil {
			t.Fatal(err)
		}
		return parsed, k, raw
	}
	ca, key, root := issue(1, nil, nil)
	_, serverKey, cert := issue(2, ca, key)
	_, clientKey, leaf := issue(3, ca, key)
	encoded, err := x509.MarshalPKCS8PrivateKey(clientKey)
	if err != nil {
		t.Fatal(err)
	}
	write := func(name string, data []byte) {
		if e := os.WriteFile(filepath.Join(dir, name), data, 0600); e != nil {
			t.Fatal(e)
		}
	}
	write("ca.pem", pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: root}))
	write("cert.pem", pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: leaf}))
	write("key.pem", pem.EncodeToMemory(&pem.Block{Type: "PRIVATE KEY", Bytes: encoded}))
	roots := x509.NewCertPool()
	roots.AddCert(ca)
	transport := &http.Transport{DialContext: func(ctx context.Context, _, _ string) (net.Conn, error) {
		return (&net.Dialer{}).DialContext(ctx, "unix", "/var/run/docker.sock")
	}}
	defer transport.CloseIdleConnections()
	proxy := httputil.NewSingleHostReverseProxy(&url.URL{Scheme: "http", Host: "localhost"})
	proxy.Transport = transport
	var mu sync.Mutex
	var networkName, networkID string
	proxy.ModifyResponse = func(response *http.Response) error {
		if response.Request.Method == "POST" && strings.HasSuffix(response.Request.URL.Path, "/networks/create") && response.StatusCode == http.StatusCreated {
			body, err := io.ReadAll(io.LimitReader(response.Body, 4097))
			_ = response.Body.Close()
			if err != nil || len(body) > 4096 {
				return fmt.Errorf("invalid network create response")
			}
			var created struct{ Id string }
			if err = json.Unmarshal(body, &created); err != nil || len(created.Id) != 64 {
				return fmt.Errorf("invalid network identity")
			}
			mu.Lock()
			networkID = created.Id
			mu.Unlock()
			response.Body = io.NopCloser(bytes.NewReader(body))
		}
		return nil
	}
	var pulled bool
	server := httptest.NewUnstartedServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		path := r.URL.Path
		read := (r.Method == "GET" || r.Method == "HEAD") && (strings.HasSuffix(path, "/info") || strings.HasSuffix(path, "/version") || strings.HasSuffix(path, "/_ping") || strings.HasSuffix(path, "/containers/json"))
		if r.Method == "POST" && strings.HasSuffix(path, "/images/create") &&
			(r.URL.Query().Get("fromImage") == "busybox" || r.URL.Query().Get("fromImage") == "docker.io/library/busybox") && r.URL.Query().Get("tag") == "1.37" {
			mu.Lock()
			pulled = true
			mu.Unlock()
			proxy.ServeHTTP(w, r)
			return
		}
		if r.Method == "GET" && strings.Contains(path, "/images/") && strings.HasSuffix(path, "busybox:1.37/json") {
			read = true
		}
		if r.Method == "POST" && strings.HasSuffix(path, "/networks/create") {
			body, err := io.ReadAll(io.LimitReader(r.Body, 4097))
			_ = r.Body.Close()
			var requested struct {
				Name   string
				Labels map[string]string
			}
			mu.Lock()
			valid := err == nil && len(body) <= 4096 && json.Unmarshal(body, &requested) == nil &&
				networkName == "" && strings.HasPrefix(requested.Name, "cmwf-") && len(requested.Name) == 37 &&
				requested.Labels["org.cmakeworkflow.run"] == requested.Name && len(requested.Labels["org.cmakeworkflow.intent"]) > 0
			if valid {
				networkName = requested.Name
			}
			mu.Unlock()
			if valid {
				r.Body = io.NopCloser(bytes.NewReader(body))
				proxy.ServeHTTP(w, r)
				return
			}
		}
		mu.Lock()
		owned := networkID != "" && strings.HasSuffix(path, "/networks/"+networkID) || networkName != "" && strings.HasSuffix(path, "/networks/"+networkName)
		mu.Unlock()
		if !read && !((r.Method == "GET" || r.Method == "DELETE") && owned) {
			t.Logf("gateway blocked %s %s", r.Method, path)
			http.Error(w, "blocked", 403)
			return
		}
		proxy.ServeHTTP(w, r)
	}))
	server.TLS = &tls.Config{MinVersion: tls.VersionTLS12, Certificates: []tls.Certificate{{Certificate: [][]byte{cert}, PrivateKey: serverKey}}, ClientAuth: tls.RequireAndVerifyClientCert, ClientCAs: roots}
	server.StartTLS()
	defer server.Close()
	t.Setenv("CMWF_DOCKER_TLS_DIRECTORY", dir)
	t.Setenv("CMWF_DOCKER_HTTPS_ENDPOINT", server.URL)
	write("compose.yaml", []byte("services:\n  probe:\n    image: busybox:1.37\n"))
	probe := request{Endpoint: server.URL, DaemonID: daemon, Project: "cmwf-tls-probe", Kind: "ComposePs"}
	ctx, cancel := context.WithTimeout(t.Context(), 2*time.Minute)
	defer cancel()
	if _, err := dispatch(ctx, probe); err != nil {
		t.Fatal(err)
	}
	probe.DaemonID = "wrong"
	if _, err := dispatch(ctx, probe); err == nil {
		t.Fatal("wrong daemon accepted")
	}
	workspace := filepath.Join(dir, "workspace")
	if err := os.Mkdir(workspace, 0700); err != nil {
		t.Fatal(err)
	}
	run := func(args ...string) {
		if output, err := exec.CommandContext(ctx, executable, args...).CombinedOutput(); err != nil {
			t.Fatalf("%v %s", err, output)
		}
	}
	run("workflow", "init", workspace)
	write("workspace/probe.json", []byte(fmt.Sprintf(`{"schemaVersion":1,"domain":"process","nodes":[{"id":"probe","docker":{"kind":"Version","backend":"EngineHttp","endpoint":%q,"daemonId":%q}}]}`, server.URL, daemon)))
	run("workflow", "docker", "run", workspace, filepath.Join(workspace, "probe.json"), filepath.Join(workspace, "results"), "tls-probe")
	write("workspace/compose.yaml", []byte("services:\n  probe:\n    image: busybox:1.37\n"))
	write("workspace/pull.json", []byte(fmt.Sprintf(`{"schemaVersion":1,"domain":"process","nodes":[{"id":"pull","docker":{"kind":"ComposePull","compose":{},"endpoint":%q,"daemonId":%q}}]}`, server.URL, daemon)))
	run("workflow", "docker", "run", workspace, filepath.Join(workspace, "pull.json"), filepath.Join(workspace, "compose-results"), "tls-compose")
	mu.Lock()
	observedPull := pulled
	mu.Unlock()
	if !observedPull {
		t.Fatal("Compose did not use the mTLS gateway")
	}
	// Use the Host's real durable admission/cleanup path through the same mTLS endpoint.
	write("workspace/network.json", []byte(fmt.Sprintf(`{"schemaVersion":1,"domain":"process","nodes":[{"id":"create","docker":{"kind":"NetworkCreate","backend":"EngineHttp","endpoint":%q,"daemonId":%q,"cleanupOnExit":true}},{"id":"inspect","dependencies":["create"],"docker":{"kind":"NetworkInspect","backend":"EngineHttp","endpoint":%q,"daemonId":%q}},{"id":"remove","dependencies":["inspect"],"docker":{"kind":"NetworkRemove","backend":"EngineHttp","endpoint":%q,"daemonId":%q,"authorizeRemoval":true}}]}`, server.URL, daemon, server.URL, daemon, server.URL, daemon)))
	t.Cleanup(func() {
		mu.Lock()
		id := networkID
		mu.Unlock()
		if id != "" {
			// Independently remove only the exact network created by this gateway on failure.
			_ = exec.Command("docker", "network", "rm", id).Run()
		}
	})
	run("workflow", "docker", "run", workspace, filepath.Join(workspace, "network.json"), filepath.Join(workspace, "network-results"), "tls-network")
	mu.Lock()
	id := networkID
	mu.Unlock()
	if id == "" {
		t.Fatal("no network was created through mTLS")
	}
	remaining, err := exec.CommandContext(ctx, "docker", "network", "ls", "--no-trunc", "--filter", "id="+id, "--format", "{{.ID}}").Output()
	if err != nil || len(bytes.TrimSpace(remaining)) != 0 {
		t.Fatal("could not establish owned network teardown", err)
	}
}
