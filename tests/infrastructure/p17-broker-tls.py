"""Exercise the published application broker in independent TLS processes (Linux runner)."""
import pathlib
import select
import subprocess
import sys
import tempfile


cli = sys.argv[1:]
with tempfile.TemporaryDirectory(prefix="p17-tls-live-") as name:
    directory = pathlib.Path(name)

    def certificate(role, common_name):
        cert = directory / (role + ".pem")
        key = directory / (role + ".key")
        purpose = "serverAuth" if role == "server" else "clientAuth"
        subprocess.run(
            ["openssl", "req", "-x509", "-newkey", "rsa:2048", "-sha256", "-nodes", "-days", "1",
             "-subj", f"/CN={common_name}", "-addext", f"extendedKeyUsage={purpose}",
             "-keyout", str(key), "-out", str(cert)],
            check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        )
        fingerprint = subprocess.check_output(
            ["openssl", "x509", "-in", str(cert), "-noout", "-fingerprint", "-sha256"], text=True,
        ).split("=")[1].strip().replace(":", "")
        return str(cert), str(key), fingerprint

    server = certificate("server", "localhost")
    client = certificate("client", "client")
    wrong = certificate("wrong", "wrong-client")
    baseline = subprocess.check_output(cli + ["framework", "components"], text=True, timeout=10)
    for peer, server_pin, allowed in [(client, server[2], True), (wrong, server[2], False), (client, wrong[2], False)]:
        process = subprocess.Popen(
            cli + ["framework", "broker", "listen", "127.0.0.1", "0", server[0], server[1], client[2]],
            stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
        )
        try:
            if not select.select([process.stdout], [], [], 10)[0]:
                raise RuntimeError("No listener readiness")
            port = process.stdout.readline().strip()
            if not port.isdecimal():
                raise RuntimeError(f"No port: {port}; {process.stderr.read()}")
            observed = subprocess.run(
                cli + ["framework", "components", "--tcp", "127.0.0.1", port, peer[0], peer[1], server_pin],
                capture_output=True, text=True, timeout=15,
            )
            output, error = process.communicate(timeout=15)
            if allowed:
                if observed.returncode != 0 or process.returncode != 0 or observed.stdout != baseline:
                    raise RuntimeError((observed, process.returncode, output, error))
                print("PASS exact component catalog over separate processes + pinned mutual TLS")
            else:
                if observed.returncode == 0 or observed.stdout or (peer == wrong and process.returncode == 0):
                    raise RuntimeError((observed, process.returncode, output, error))
                print("PASS incorrect certificate pin denies service; no inventory returned")
        finally:
            if process.poll() is None:
                process.kill()
                process.wait()
