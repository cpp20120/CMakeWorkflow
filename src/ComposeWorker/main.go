// One request per supervised process. No retries and no SDK output on the protocol stream.
package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	dockercli "github.com/docker/cli/cli"
	"github.com/docker/go-connections/tlsconfig"
	"io"
	"net/url"
	"os"
	"os/signal"
	"path/filepath"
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
	AuthorizeRemoval                                bool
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

func (c *capture) Log(name, message string) { _, _ = c.Write([]byte(name + " | " + message + "\n")) }
func (c *capture) Err(name, message string) { c.Log(name, message) }
func (c *capture) Status(string, string)    {}

func target(opts *flags.ClientOptions, r request) error {
	if r.DaemonID == "" {
		return refused
	}
	if strings.HasPrefix(r.Endpoint, "unix:///") || strings.HasPrefix(r.Endpoint, "npipe:////./pipe/") {
		opts.Hosts = []string{r.Endpoint}
		return nil
	}
	u, err := url.Parse(r.Endpoint)
	dir := os.Getenv("CMWF_DOCKER_TLS_DIRECTORY")
	if err != nil || u.Scheme != "https" || u.User != nil || u.Hostname() == "" || u.Port() == "" || (u.Path != "" && u.Path != "/") || u.RawQuery != "" || u.Fragment != "" || r.Endpoint != os.Getenv("CMWF_DOCKER_HTTPS_ENDPOINT") || !filepath.IsAbs(dir) {
		return refused
	}
	opts.Hosts = []string{"tcp://" + u.Host}
	opts.TLS = true
	opts.TLSVerify = true
	opts.TLSOptions = &tlsconfig.Options{CAFile: filepath.Join(dir, "ca.pem"), CertFile: filepath.Join(dir, "cert.pem"), KeyFile: filepath.Join(dir, "key.pem")}
	return nil
}

func remotePath(dir, source, remote string) (string, error) {
	if !filepath.IsAbs(source) || !filepath.IsAbs(remote) || filepath.Clean(remote) == "/" {
		return "", refused
	}
	rel, err := filepath.Rel(dir, source)
	if err != nil || !filepath.IsLocal(rel) {
		return "", refused
	}
	return filepath.Join(remote, rel), nil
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
		if err = target(opts, r); err != nil {
			return out, err
		}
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
	var services []string
	if r.Kind == "ComposeJob" {
		if r.Service == "" {
			return out, refused
		}
		services = []string{r.Service}
	}
	project, err := svc.LoadProject(ctx, api.ProjectLoadOptions{Services: services, ProjectName: r.Project, ConfigPaths: r.Files, WorkingDir: dir, EnvFiles: r.EnvFiles, Profiles: r.Profiles, Offline: true})
	if err != nil || project.Name != r.Project {
		return out, refused
	}
	if strings.HasPrefix(r.Endpoint, "https://") {
		// A remote daemon does not see the Host filesystem. Only pre-staged bind inputs are portable.
		if len(project.Secrets) > 0 || len(project.Configs) > 0 {
			return out, refused
		}
		for name, service := range project.Services {
			for i, v := range service.Volumes {
				if v.Type != "bind" {
					continue
				}
				source, e := remotePath(dir, v.Source, os.Getenv("CMWF_DOCKER_REMOTE_ROOT"))
				if e != nil {
					return out, e
				}
				service.Volumes[i].Source = source
				if v.Bind != nil {
					service.Volumes[i].Bind.CreateHostPath = false
				}
			}
			project.Services[name] = service
		}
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
	case "ComposeBuild":
		err = svc.Build(ctx, project, api.BuildOptions{})
	case "ComposePull":
		err = svc.Pull(ctx, project, api.PullOptions{})
	case "ComposeDown":
		if !r.AuthorizeRemoval {
			return out, refused
		}
		err = svc.Down(ctx, r.Project, api.DownOptions{Project: project})
	case "ComposeLogs":
		err = svc.Logs(ctx, r.Project, &captureOut, api.LogOptions{Project: project, Tail: "all"})
	case "ComposeJob":
		err = svc.Up(ctx, project, api.UpOptions{Create: api.CreateOptions{Services: services}, Start: api.StartOptions{Project: project, Attach: &captureOut, OnExit: api.CascadeStop, ExitCodeFrom: r.Service, Services: services}})
		var status dockercli.StatusError
		if errors.As(err, &status) && status.StatusCode > 0 && status.StatusCode <= 255 {
			out.ExitCode = status.StatusCode
			err = nil
		}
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
	default:
		return out, refused
	}
	if r.Kind == "ComposeExec" || r.Kind == "ComposeLogs" || r.Kind == "ComposeJob" {
		captureOut.mu.Lock()
		defer captureOut.mu.Unlock()
		if captureOut.overflow {
			return out, io.ErrShortWrite
		}
		out.Output = append(out.Output, captureOut.buf.Bytes()...)
	}
	if len(out.Output) > maxOutput {
		return out, io.ErrShortWrite
	}
	return out, err
}
