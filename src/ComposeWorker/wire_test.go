package main

import (
	"bytes"
	"encoding/base64"
	"encoding/hex"
	"os"
	"reflect"
	"strings"
	"testing"

	"capnproto.org/go/capnp/v3"
	wire "github.com/cpp20120/CMakeWorkflow/composeworker/wire"
)

func fixture(t *testing.T, name string) []byte {
	t.Helper()
	contents, err := os.ReadFile("../../tests/fixtures/docker-wire/" + name + ".hex")
	if err != nil {
		t.Fatal(err)
	}
	frame, err := hex.DecodeString(strings.TrimSpace(string(contents)))
	if err != nil {
		t.Fatal(err)
	}
	return frame
}

func TestBinaryRequest(t *testing.T) {
	frame := fixture(t, "request-v2")
	arg := base64.StdEncoding.EncodeToString(frame)
	got, err := readRequest(arg)
	want := request{Protocol: 2, SDK: sdk, Kind: "ComposeExec", Project: "cmwf-wire", Endpoint: "unix:///var/run/docker.sock", DaemonID: "daemon-test", Service: "api", Files: []string{"/workspace/compose.yaml", "/workspace/override.yaml"}, Profiles: []string{"test"}, EnvFiles: []string{"/workspace/.env"}, Arguments: []string{"echo", "two words; literal", "", "Привет"}}
	if err != nil || !reflect.DeepEqual(got, want) {
		t.Fatalf("request mismatch: %+v %v", got, err)
	}
	for _, bad := range []string{"", arg + "\n", base64.StdEncoding.EncodeToString(append(append([]byte(nil), frame...), 0)), base64.StdEncoding.EncodeToString(frame[:len(frame)-1]), base64.StdEncoding.EncodeToString([]byte(`{"Protocol":1}`)), strings.Repeat("a", maxArgument+1)} {
		if _, err := readRequest(bad); err == nil {
			t.Fatal("malformed frame accepted")
		}
	}
}

func TestBinaryReply(t *testing.T) {
	reference := fixture(t, "response-v2")
	var output bytes.Buffer
	if err := writeResponse(&output, response{Protocol: protocol, SDK: sdk, Kind: "ComposeExec", ExitCode: 23, Output: []byte("worker result\x00")}); err != nil {
		t.Fatal(err)
	}
	for _, frame := range [][]byte{reference, output.Bytes()} {
		message, err := capnp.Unmarshal(frame)
		if err != nil {
			t.Fatal(err)
		}
		root, err := wire.ReadRootWorkerResponse(message)
		if err != nil {
			t.Fatal(err)
		}
		data, err := root.Output()
		if err != nil || root.Protocol() != 2 || root.Kind() != 32 || root.ExitCode() != 23 || !bytes.Equal(data, []byte("worker result\x00")) {
			t.Fatal("reply mismatch", err)
		}
		message.Release()
	}
	output.Reset()
	if err := writeResponse(&output, response{Protocol: protocol, SDK: sdk, Kind: "ComposeUp", Output: []byte{}}); err != nil {
		t.Fatal(err)
	}
	message, err := capnp.Unmarshal(output.Bytes())
	if err != nil {
		t.Fatal(err)
	}
	defer message.Release()
	root, err := wire.ReadRootWorkerResponse(message)
	if err != nil || !root.HasOutput() {
		t.Fatal("missing explicit empty reply", err)
	}
}
