package main

import (
	"bytes"
	"encoding/base64"
	"errors"
	"io"
	"strings"
	"unicode/utf8"

	"capnproto.org/go/capnp/v3"
	wire "github.com/cpp20120/CMakeWorkflow/composeworker/wire"
)

const protocol = 2
const maxArgument = 24 * 1024

// These are the stable DockerOperationKind ordinals in the .NET public contract.
var kinds = map[uint16]string{
	20: "ComposeVersion", 21: "ComposeConfig", 22: "ComposeBuild", 23: "ComposePull",
	24: "ComposeUp", 25: "ComposeReady", 26: "ComposeStart", 27: "ComposeStop",
	28: "ComposeRestart", 29: "ComposeDown", 30: "ComposePs", 31: "ComposeLogs",
	32: "ComposeExec", 33: "ComposeJob",
}

func readRequest(argument string) (request, error) {
	var r request
	if len(argument) == 0 || len(argument) > maxArgument {
		return r, refused
	}
	frame, err := base64.StdEncoding.Strict().DecodeString(argument)
	if err != nil || base64.StdEncoding.EncodeToString(frame) != argument {
		return r, refused
	}
	reader := bytes.NewReader(frame)
	decoder := capnp.NewDecoder(reader)
	decoder.MaxMessageSize = maxArgument
	msg, err := decoder.Decode()
	if err != nil || reader.Len() != 0 {
		return r, refused
	}
	defer msg.Release()
	msg.TraverseLimit = maxArgument * 4
	msg.DepthLimit = 8
	root, err := wire.ReadRootWorkerRequest(msg)
	if err != nil || root.Protocol() != protocol {
		return r, refused
	}
	kind, ok := kinds[root.Kind()]
	if !ok {
		return r, refused
	}
	r.Protocol, r.Kind, r.AuthorizeRemoval = int(root.Protocol()), kind, root.AuthorizeRemoval()
	fields := []struct {
		read func() (string, error)
		dst  *string
	}{
		{root.Sdk, &r.SDK}, {root.Project, &r.Project}, {root.Endpoint, &r.Endpoint},
		{root.DaemonId, &r.DaemonID}, {root.Service, &r.Service},
	}
	for _, field := range fields {
		value, e := field.read()
		if e != nil || !validText(value) {
			return r, refused
		}
		*field.dst = value
	}
	if r.SDK != sdk {
		return r, refused
	}
	lists := []struct {
		read  func() (capnp.TextList, error)
		dst   *[]string
		limit int
	}{
		{root.Files, &r.Files, 128}, {root.Profiles, &r.Profiles, 128},
		{root.EnvironmentFiles, &r.EnvFiles, 128}, {root.Arguments, &r.Arguments, 256},
	}
	for _, field := range lists {
		list, e := field.read()
		if e != nil || list.Len() > field.limit {
			return r, refused
		}
		*field.dst = make([]string, list.Len())
		for i := range *field.dst {
			value, e := list.At(i)
			if e != nil || !validText(value) {
				return r, refused
			}
			(*field.dst)[i] = value
		}
	}
	if len(r.Files)+len(r.Profiles)+len(r.EnvFiles) > 128 {
		return r, refused
	}
	return r, nil
}

func validText(value string) bool {
	return utf8.ValidString(value) && !strings.ContainsRune(value, 0)
}

func writeResponse(dst io.Writer, result response) error {
	var ordinal uint16
	for id, kind := range kinds {
		if kind == result.Kind {
			ordinal = id
			break
		}
	}
	if ordinal == 0 || result.Protocol != protocol || result.SDK != sdk ||
		result.ExitCode < 0 || result.ExitCode > 255 || len(result.Output) > maxOutput {
		return refused
	}
	msg, seg, err := capnp.NewMessage(capnp.SingleSegment(nil))
	if err != nil {
		return err
	}
	defer msg.Release()
	root, err := wire.NewRootWorkerResponse(seg)
	if err != nil {
		return err
	}
	root.SetProtocol(protocol)
	root.SetKind(ordinal)
	root.SetExitCode(uint16(result.ExitCode))
	if err = root.SetSdk(sdk); err != nil {
		return err
	}
	if err = root.SetOutput(result.Output); err != nil {
		return err
	}
	if !root.HasOutput() {
		// The protocol requires an explicit Data value, even for empty stdout.
		return errors.New("Compose worker response is missing output")
	}
	return capnp.NewEncoder(dst).Encode(msg)
}
