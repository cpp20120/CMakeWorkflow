package main

import (
	"bytes"
	"os"
	"testing"
)

func TestProjection(t *testing.T) {
	t.Chdir(t.TempDir())
	files := map[string]string{
		"base.yaml":     "services:\n  db:\n    image: busybox\n  app:\n    image: busybox\n    profiles: [test]\n    environment: [PASSWORD=hidden]\n",
		"override.yaml": "services:\n  app:\n    depends_on: [db]\n",
	}
	for path, body := range files {
		if err := os.WriteFile(path, []byte(body), 0600); err != nil {
			t.Fatal(err)
		}
	}
	r := request{Kind: "ComposeConfig", Project: "cmwf-test", Files: []string{"base.yaml", "override.yaml"}, Profiles: []string{"test"}}
	result, err := dispatch(t.Context(), r)
	if err != nil || string(result.Output) != `{"app":{"db":"service_started"},"db":{}}` {
		t.Fatalf("invalid graph: %q %v", result.Output, err)
	}
	if bytes.Contains(result.Output, []byte("hidden")) {
		t.Fatal("environment escaped projection")
	}
}
func TestRejectUnpinnedAndRemote(t *testing.T) {
	for _, endpoint := range []string{"", "tcp://localhost:2375", "ssh://example.org"} {
		_, err := dispatch(t.Context(), request{Kind: "ComposeUp", Project: "cmwf-test", Endpoint: endpoint, DaemonID: "fake"})
		if err == nil {
			t.Fatal("accepted invalid endpoint")
		}
	}
}
func TestOutputLimit(t *testing.T) {
	var c capture
	if _, err := c.Write(make([]byte, maxOutput+1)); err == nil || !c.overflow {
		t.Fatal("missing limit")
	}
}

func TestRemotePath(t *testing.T) {
	got, err := remotePath("/host/app", "/host/app/dist/main.js", "/daemon/app")
	if err != nil || got != "/daemon/app/dist/main.js" {
		t.Fatal(got, err)
	}
	for _, src := range []string{"../secret", "/host/app2/secret", "/host/app/../secret"} {
		if _, err = remotePath("/host/app", src, "/daemon/app"); err == nil {
			t.Fatal(src)
		}
	}
}
