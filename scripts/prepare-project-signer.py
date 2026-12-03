#!/usr/bin/env python3
"""Provision the owner-managed code-signing identity for Fari previews."""

import argparse
import base64
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import re
import secrets
import shlex
import shutil
import signal
import ssl
import subprocess
import sys
import tempfile


SECURITY = "/usr/bin/security"
OPENSSL = "/usr/bin/openssl"
REPO = "github.com/dm1trienko/Fari"
ROOT = Path(__file__).resolve().parents[1]
PIN = ROOT / "scripts/fari-project-signer.sha256"
DEFAULT_DIRECTORY = Path.home() / "Library/Application Support/Fari/Release Signing"
CERT_NAME = "Fari Project Signing"
KEYCHAIN_PASSWORD = "local.eremey.fari.project-signing.keychain"
RECOVERY_PASSWORD = "local.eremey.fari.project-signing.recovery"
CI_ARCHIVE = "FARI_PROJECT_SIGNER_P12_BASE64"
CI_PASSWORD = "FARI_PROJECT_SIGNER_P12_PASSWORD"
PEM_CERT = rb"-----BEGIN CERTIFICATE-----.*?-----END CERTIFICATE-----"


class SignerError(Exception):
    pass


def quiet_run(command, error, data=None):
    result = subprocess.run(command, input=data, capture_output=True, check=False)
    if result.returncode:
        raise SignerError(error)
    return result.stdout


def keychain_command(*arguments):
    # Keep passphrases out of process arguments and suppress diagnostics.
    arguments = [str(argument) for argument in arguments]
    if any(any(c in argument for c in "\r\n\x00") for argument in arguments):
        raise SignerError("A keychain command argument contains a line break or null.")
    line = " ".join('"' + argument.replace("\\", "\\\\").replace('"', '\\"') + '"'
                    for argument in arguments)
    return quiet_run([SECURITY, "-p", ""], f"Keychain command failed: {arguments[0]}.", (line + "\n").encode())


class OwnerPasswords:
    def __init__(self):
        output = quiet_run([SECURITY, "login-keychain"], "Cannot locate the login keychain.")
        self.login, = shlex.split(os.fsdecode(output))

    def arguments(self, service):
        return ["-s", service, "-a", "Fari"]

    def store(self, service, password):
        keychain_command("add-generic-password", *self.arguments(service), "-w", password,
                         "-T", SECURITY, self.login)

    def read(self, service):
        return quiet_run([SECURITY, "find-generic-password", *self.arguments(service), "-w", self.login],
                         f"The login keychain item {service} is unavailable.").decode().rstrip("\r\n")

    def remove(self, service):
        quiet_run([SECURITY, "delete-generic-password", *self.arguments(service), self.login],
                  f"Could not remove the incomplete item {service}.")


def one_certificate(pem):
    certificates = re.findall(PEM_CERT, pem, flags=re.DOTALL)
    if len(certificates) != 1:
        raise SignerError("Exactly one Fari signing certificate is required.")
    return ssl.PEM_cert_to_DER_cert(certificates[0].decode("ascii"))


def detach_from_search_list(keychain):
    output = quiet_run([SECURITY, "list-keychains", "-d", "user"], "Could not read the keychain search list.")
    paths = shlex.split(os.fsdecode(output))
    filtered = [path for path in paths if Path(path).resolve() != keychain]
    if paths != filtered:
        quiet_run([SECURITY, "list-keychains", "-d", "user", "-s", *filtered],
                  "Could not detach the project keychain from the search list.")


def write_exclusive(path, data, mode=0o600):
    fd = os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, mode)
    with os.fdopen(fd, "wb") as file:
        file.write(data)
        os.fchmod(file.fileno(), mode)


class Signer:
    def __init__(self, directory, passwords):
        self.directory = directory.expanduser().resolve()
        if self.directory == ROOT or ROOT in self.directory.parents:
            raise SignerError("Keep the private signing directory outside the repository.")
        self.passwords = passwords
        self.keychain = self.directory / "Fari.keychain-db"
        self.certificate = self.directory / "Fari.certificate.pem"
        self.recovery = self.directory / "Fari.recovery.p12"

    def create(self):
        self.directory.mkdir(mode=0o700, parents=True, exist_ok=False)
        created_item = False
        keychain_password = secrets.token_urlsafe(36)
        try:
            with tempfile.TemporaryDirectory(dir=self.directory) as staging:
                staging = Path(staging)
                wrapper = secrets.token_urlsafe(36)
                wrapper_input = (wrapper + "\n").encode()
                configuration = staging / "signer.cnf"
                key = staging / "key.pem"
                p12 = staging / "identity.p12"
                configuration.write_text(f"""[req]
prompt = no
distinguished_name = subject
x509_extensions = purpose
[subject]
CN = {CERT_NAME}
[purpose]
basicConstraints = critical,CA:false
keyUsage = critical,digitalSignature
extendedKeyUsage = codeSigning
""", encoding="ascii")
                quiet_run([OPENSSL, "req", "-new", "-x509", "-sha256", "-days", "3650",
                           "-newkey", "rsa:3072", "-config", configuration, "-keyout", key,
                           "-passout", "stdin", "-out", self.certificate],
                          "Could not generate the Fari signing certificate.", wrapper_input)
                quiet_run([OPENSSL, "pkcs12", "-export", "-inkey", key, "-in", self.certificate,
                           "-name", CERT_NAME, "-out", p12, "-passin", "stdin", "-passout", "stdin",
                           "-keypbe", "PBE-SHA1-3DES", "-certpbe", "PBE-SHA1-3DES"],
                          "Could not wrap the new identity for Keychain import.", wrapper_input * 2)
                keychain_command("create-keychain", "-p", keychain_password, self.keychain)
                keychain_command("unlock-keychain", "-p", keychain_password, self.keychain)
                keychain_command("set-keychain-settings", "-lut", "3600", self.keychain)
                keychain_command("import", p12, "-k", self.keychain, "-f", "pkcs12", "-P", wrapper,
                                 "-T", "/usr/bin/codesign", "-T", SECURITY)
                keychain_command("set-key-partition-list", "-S", "apple-tool:", "-s", "-k", keychain_password,
                                 self.keychain)
                self.identity()
                keychain_command("lock-keychain", self.keychain)
                detach_from_search_list(self.keychain)
                self.passwords.store(KEYCHAIN_PASSWORD, keychain_password)
                created_item = True
        except BaseException:
            if self.keychain.is_file():
                keychain_command("delete-keychain", self.keychain)
            if created_item:
                self.passwords.remove(KEYCHAIN_PASSWORD)
            self.certificate.unlink(missing_ok=True)
            self.directory.rmdir()
            raise

    def identity(self):
        if self.directory.stat().st_mode & 0o077:
            raise SignerError("The signing directory must be private (mode 0700).")
        certificate = one_certificate(self.certificate.read_bytes())
        listed = quiet_run([SECURITY, "find-certificate", "-a", "-p", self.keychain],
                           "Could not read the dedicated Fari signing certificate.")
        if one_certificate(listed) != certificate:
            raise SignerError("The certificate in the Fari keychain differs from the saved copy.")
        return hashlib.sha1(certificate).hexdigest().upper(), hashlib.sha256(certificate).hexdigest().upper()

    @contextmanager
    def unlocked(self):
        password = self.passwords.read(KEYCHAIN_PASSWORD)
        keychain_command("unlock-keychain", "-p", password, self.keychain)
        try:
            yield
        finally:
            keychain_command("lock-keychain", self.keychain)

    def pin(self):
        _, fingerprint = self.identity()
        value = (fingerprint + "\n").encode("ascii")
        if not PIN.exists():
            write_exclusive(PIN, value, mode=0o644)
        elif PIN.read_bytes() != value:
            raise SignerError("The existing public pin belongs to another signer.")

    def recovery_archive(self):
        certificate = one_certificate(self.certificate.read_bytes())
        self.identity()
        if self.recovery.exists():
            password = self.passwords.read(RECOVERY_PASSWORD)
            self.check_archive(self.recovery, password, certificate)
        else:
            password = secrets.token_urlsafe(36)
            with tempfile.TemporaryDirectory(dir=self.directory) as staging:
                temporary = Path(staging) / "recovery.p12"
                with self.unlocked():
                    keychain_command("export", "-k", self.keychain, "-t", "identities", "-f", "pkcs12",
                                     "-P", password, "-o", temporary)
                self.check_archive(temporary, password, certificate)
                temporary.chmod(0o600)
                self.passwords.store(RECOVERY_PASSWORD, password)
                try:
                    os.link(temporary, self.recovery)
                except BaseException:
                    self.passwords.remove(RECOVERY_PASSWORD)
                    raise
        return self.recovery.read_bytes(), password

    def check_archive(self, archive, password, certificate):
        exported = quiet_run([OPENSSL, "pkcs12", "-in", archive, "-nokeys", "-passin", "stdin"],
                             "The recovery archive failed its password or integrity check.",
                             (password + "\n").encode())
        if one_certificate(exported) != certificate:
            raise SignerError("The recovery archive contains the wrong certificate.")

    def status(self):
        sha1, sha256 = self.identity()
        print(f"FARI_PROJECT_SIGNER_KEYCHAIN={self.keychain}")
        print(f"FARI_PROJECT_SIGN_IDENTITY={sha1}")
        print(f"FARI_PROJECT_SIGNER_SHA256={sha256}")
        date = quiet_run([OPENSSL, "x509", "-in", self.certificate, "-enddate", "-noout"],
                         "Could not read the certificate expiration.")
        print(date.decode("ascii").strip())

    def run(self, command):
        identity, fingerprint = self.identity()
        if PIN.read_text(encoding="ascii").strip() != fingerprint:
            raise SignerError("The public pin does not match the project signing identity.")
        with self.unlocked():
            return subprocess.run(command, env={**os.environ, "FARI_PROJECT_SIGN_IDENTITY": identity,
                                                "FARI_PROJECT_SIGNER_KEYCHAIN": str(self.keychain)},
                                  check=False).returncode

    def configure_github(self):
        gh = shutil.which("gh")
        if not gh:
            raise SignerError("Install and sign in to the GitHub CLI before configuring release secrets.")
        response = quiet_run([gh, "repo", "view", REPO, "--json", "nameWithOwner"],
                             "Could not access the Fari repository with the GitHub CLI.")
        if json.loads(response)["nameWithOwner"].casefold() != "dm1trienko/fari":
            raise SignerError("The GitHub CLI resolved an unexpected repository.")
        self.pin()
        archive, password = self.recovery_archive()
        quiet_run([gh, "secret", "set", CI_ARCHIVE, "--repo", REPO],
                  f"Could not configure {CI_ARCHIVE}.", base64.b64encode(archive))
        quiet_run([gh, "secret", "set", CI_PASSWORD, "--repo", REPO],
                  f"Could not configure {CI_PASSWORD}. Run this command again to complete the pair.", password.encode())
        response = quiet_run([gh, "secret", "list", "--repo", REPO, "--json", "name"],
                             "Could not verify the GitHub secret names.")
        if not {CI_ARCHIVE, CI_PASSWORD} <= {item["name"] for item in json.loads(response)}:
            raise SignerError("GitHub did not report both Fari signing secrets.")
        print(f"Configured {CI_ARCHIVE} and {CI_PASSWORD} for {REPO}.")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--directory", type=Path, default=DEFAULT_DIRECTORY)
    commands = parser.add_subparsers(dest="action", required=True)
    commands.add_parser("create", help="Create the project identity and store its password in the login keychain.")
    commands.add_parser("status", help="Print only the public signing identifiers and expiration.")
    commands.add_parser("pin", help="Record the SHA-256 public certificate pin in the repository.")
    commands.add_parser("backup", help="Make or verify an encrypted recovery archive in the private directory.")
    commands.add_parser("configure-github", help="Set the two Fari project signing secrets on GitHub.")
    run = commands.add_parser("run", help="Run a local build command with the dedicated signer unlocked.")
    run.add_argument("command", nargs=argparse.REMAINDER)
    options = parser.parse_args(argv)
    if sys.platform != "darwin":
        raise SignerError("Fari project signing requires macOS Keychain and codesign.")
    os.umask(0o077)
    signer = Signer(options.directory, OwnerPasswords())
    if options.action == "create":
        if PIN.exists():
            raise SignerError("A Fari signer is already pinned. Restore that signer instead of creating a new one.")
        signer.create()
        signer.status()
    elif options.action == "backup":
        signer.recovery_archive()
        print(f"Encrypted backup: {signer.recovery}")
        print(f"Its password is in the login keychain item {RECOVERY_PASSWORD}.")
    elif options.action == "configure-github":
        signer.configure_github()
    elif options.action == "pin":
        signer.pin()
    elif options.action == "run":
        command = options.command
        if command and command[0] == "--":
            command = command[1:]
        if not command:
            parser.error("run requires a command after --")
        return signer.run(command)
    else:
        signer.status()
    return 0


def terminate(number, _):
    raise SystemExit(128 + number)


if __name__ == "__main__":
    signal.signal(signal.SIGTERM, terminate)
    try:
        sys.exit(main())
    except (SignerError, OSError, ValueError) as error:
        sys.exit(str(error))
