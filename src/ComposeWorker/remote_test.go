package main

import (
	"context"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/tls"
	"crypto/x509"
	"encoding/pem"
	"fmt"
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
	"testing"
	"time"
)

// A short-lived mutually authenticated loopback gateway only permits read-only Docker requests.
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
	server := httptest.NewUnstartedServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if (r.Method != "GET" && r.Method != "HEAD") || !(strings.HasSuffix(r.URL.Path, "/info") || strings.HasSuffix(r.URL.Path, "/version") || strings.HasSuffix(r.URL.Path, "/_ping") || strings.HasSuffix(r.URL.Path, "/containers/json")) {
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
	ctx, cancel := context.WithTimeout(t.Context(), time.Minute)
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
}
