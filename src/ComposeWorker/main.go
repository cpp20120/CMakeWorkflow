// One request per supervised process. No retries and no SDK output on the protocol stream.
package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"os"
	"os/signal"
	"strings"
	"sync"

	"github.com/docker/cli/cli/command"
	"github.com/docker/cli/cli/flags"
	"github.com/docker/compose/v5/pkg/api"
	"github.com/docker/compose/v5/pkg/compose"
	"github.com/moby/moby/client"
)

const sdk = "5.8.1"
const maxOutput = 5 << 20

type request struct {
	Protocol                                        int
	SDK, Kind, Project, Endpoint, DaemonID, Service string
	Files, Profiles, EnvFiles, Arguments            []string
}
type response struct {
	Protocol  int
	SDK, Kind string
	ExitCode  int
	Output    []byte
}
type capture struct {
	mu       sync.Mutex
	buf      bytes.Buffer
	overflow bool
}

func (c *capture) Write(p []byte) (int, error) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.buf.Len()+len(p) > maxOutput {
		c.overflow = true
		return 0, io.ErrShortWrite
	}
	return c.buf.Write(p)
}

func main() {
	if len(os.Args) != 3 || os.Args[1] != "--cmwf-compose-v1" || len(os.Args[2]) > 24576 {
		os.Exit(64)
	}
	var r request
	if json.Unmarshal([]byte(os.Args[2]), &r) != nil || r.Protocol != 1 || r.SDK != sdk {
		os.Exit(65)
	}
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt)
	defer stop()
	result, err := dispatch(ctx, r)
	if err != nil {
		os.Exit(70)
	}
	if json.NewEncoder(os.Stdout).Encode(result) != nil {
		os.Exit(74)
	}
}

var refused = errors.New("invalid request or target")

func dispatch(ctx context.Context, r request) (response, error) {
	out := response{Protocol: 1, SDK: sdk, Kind: r.Kind, Output: []byte{}}
	if r.Kind == "ComposeVersion" {
		out.Output = []byte(sdk + "\n")
		return out, nil
	}
	if !strings.HasPrefix(r.Project, "cmwf-") {
		return out, refused
	}
	var captureOut capture
	var stdout io.Writer = io.Discard
	if r.Kind == "ComposeExec" {
		stdout = &captureOut
	}
	cli, err := command.NewDockerCli(command.WithOutputStream(stdout), command.WithErrorStream(io.Discard))
	if err != nil {
		return out, err
	}
	opts := flags.NewClientOptions()
	if r.Kind != "ComposeConfig" {
		if r.DaemonID == "" || !(strings.HasPrefix(r.Endpoint, "unix:///") || strings.HasPrefix(r.Endpoint, "npipe:////./pipe/")) {
			return out, refused
		}
		opts.Hosts = []string{r.Endpoint}
	}
	if err = cli.Initialize(opts); err != nil {
		return out, err
	}
	if r.Kind != "ComposeConfig" {
		info, e := cli.Client().Info(ctx, client.InfoOptions{})
		if e != nil || info.Info.ID != r.DaemonID {
			return out, refused
		}
	}
	api.ComposeVersion = sdk
	svc, err := compose.NewComposeService(cli)
	if err != nil {
		return out, err
	}
	dir, err := os.Getwd()
	if err != nil {
		return out, err
	}
	project, err := svc.LoadProject(ctx, api.ProjectLoadOptions{ProjectName: r.Project, ConfigPaths: r.Files, WorkingDir: dir, EnvFiles: r.EnvFiles, Profiles: r.Profiles, Offline: true})
	if err != nil || project.Name != r.Project {
		return out, refused
	}
	switch r.Kind {
	case "ComposeConfig":
		graph := map[string]map[string]string{}
		for name, service := range project.Services {
			deps := map[string]string{}
			for key, dep := range service.DependsOn {
				deps[key] = dep.Condition
			}
			graph[name] = deps
		}
		out.Output, err = json.Marshal(graph)
	case "ComposeUp":
		err = svc.Up(ctx, project, api.UpOptions{Start: api.StartOptions{Project: project}})
	case "ComposeStart", "ComposeReady":
		err = svc.Start(ctx, r.Project, api.StartOptions{Project: project, Wait: r.Kind == "ComposeReady"})
	case "ComposeStop":
		err = svc.Stop(ctx, r.Project, api.StopOptions{Project: project})
	case "ComposeRestart":
		err = svc.Restart(ctx, r.Project, api.RestartOptions{Project: project})
	case "ComposePs":
		var list []api.ContainerSummary
		list, err = svc.Ps(ctx, r.Project, api.PsOptions{Project: project, All: true})
		rows := make([]map[string]string, 0, len(list))
		for _, c := range list {
			rows = append(rows, map[string]string{"id": c.ID, "service": c.Service, "state": string(c.State)})
		}
		if err == nil {
			out.Output, err = json.Marshal(rows)
		}
	case "ComposeExec":
		if len(r.Arguments) == 0 || r.Service == "" {
			return out, refused
		}
		out.ExitCode, err = svc.Exec(ctx, r.Project, api.RunOptions{Project: project, Service: r.Service, Command: r.Arguments, Index: 1})
		if out.ExitCode > 0 && out.ExitCode <= 255 {
			err = nil
		}
		captureOut.mu.Lock()
		defer captureOut.mu.Unlock()
		if captureOut.overflow {
			return out, io.ErrShortWrite
		}
		out.Output = append(out.Output, captureOut.buf.Bytes()...)
	default:
		return out, refused
	}
	if len(out.Output) > maxOutput {
		return out, io.ErrShortWrite
	}
	return out, err
}
