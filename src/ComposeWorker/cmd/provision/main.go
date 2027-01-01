// Provision a fresh, trusted Host publish directory before local activation or approved SFTP deployment.
package main

import (
	"crypto/sha256"
	"flag"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
)

func main() {
	destination := flag.String("publish", "", "fresh Host publish directory")
	target := flag.String("goos", runtime.GOOS, "target operating system")
	arch := flag.String("goarch", runtime.GOARCH, "target processor")
	flag.Parse()
	if err := install(*destination, *target, *arch); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
}

func install(dir, target, arch string) error {
	if dir == "" || (target != "linux" && target != "windows" && target != "darwin") || (arch != "amd64" && arch != "arm64") {
		return fmt.Errorf("provide a supported target and --publish")
	}
	ext := ""
	if target == "windows" {
		ext = ".exe"
	}
	host, err := os.Lstat(filepath.Join(dir, "CMakeWorkflow"+ext))
	if err != nil || !host.Mode().IsRegular() {
		return fmt.Errorf("expected a published Host")
	}
	staging, err := os.MkdirTemp(dir, ".compose-stage-")
	if err != nil {
		return err
	}
	defer os.RemoveAll(staging)
	name := "cmwf-compose-v2" + ext
	file := filepath.Join(staging, name)
	build := exec.Command("go", "build", "-mod=readonly", "-trimpath", "-o", file, ".")
	build.Env = append(os.Environ(), "GOOS="+target, "GOARCH="+arch, "CGO_ENABLED=0", "GOWORK=off", "GOFLAGS=")
	build.Stderr = os.Stderr
	if err = build.Run(); err != nil {
		return err
	}
	binary, err := os.Open(file)
	if err != nil {
		return err
	}
	hash := sha256.New()
	_, err = io.Copy(hash, binary)
	closeErr := binary.Close()
	if err != nil {
		return err
	}
	if closeErr != nil {
		return closeErr
	}
	digest := fmt.Sprintf("%x\n", hash.Sum(nil))
	if err = os.WriteFile(file+".sha256", []byte(digest), 0600); err != nil {
		return err
	}
	path := filepath.Join(dir, name)
	// No replacement of deployed files. An incomplete pair cannot pass the Host digest check.
	if err = os.Link(file, path); err != nil {
		return err
	}
	if err = os.Link(file+".sha256", path+".sha256"); err != nil {
		return err
	}
	fmt.Print(digest)
	return nil
}
