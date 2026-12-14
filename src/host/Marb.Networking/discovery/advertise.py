#!/usr/bin/env python3
"""Optional Linux LAN advertisement via the distribution's Avahi system daemon.

No credentials, trust material, remote commands, or VPN setup in DNS-SD.
A host supervisor supplies an explicit private listener and the real TLS leaf
fingerprint via protected install state. No service is published until the
address belongs to the selected interface and that exact leaf is reachable.
"""
from __future__ import annotations

import argparse
from dataclasses import dataclass
import hashlib
import hmac
import ipaddress
import json
import logging
import re
import signal
import socket
import ssl
import subprocess
import threading
import time
from typing import Callable, Protocol

LOG = logging.getLogger("marb.discovery")
LAN = tuple(ipaddress.IPv4Network(net) for net in ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16"))
AVAHI = "org.freedesktop.Avahi"
GROUP = AVAHI + ".EntryGroup"
SERVICE_TYPE = "_marb._tcp"
IPV4 = 0
SERVER_RUNNING = 2
GROUP_REGISTERING = 1
GROUP_ESTABLISHED = 2
PUBLISH_NO_REVERSE = 16
PUBLISH_NO_COOKIE = 32
PUBLISH_USE_MULTICAST = 256
CALL_TIMEOUT = 2.0
INTERVAL = 5.0


@dataclass(frozen=True)
class Config:
    interface: str
    address: ipaddress.IPv4Address
    port: int
    label: str
    fingerprint: str

    @staticmethod
    def parse(interface: str, address: str, port: int, label: str, fingerprint: str) -> Config:
        if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_.-]{0,14}", interface):
            raise ValueError("invalid LAN interface")
        ip = ipaddress.IPv4Address(address)
        if not any(ip in network for network in LAN):
            raise ValueError("explicit RFC1918 LAN IPv4 address required")
        if not 1 <= port <= 65535:
            raise ValueError("invalid HTTPS port")
        # This is an independently chosen opaque discovery label, never a user,
        # household name, UUID, certificate fingerprint, or permanent token.
        if not re.fullmatch(r"marb-[a-z0-9]{8,24}", label):
            raise ValueError("invalid opaque discovery label")
        if not re.fullmatch(r"[0-9a-f]{64}", fingerprint):
            raise ValueError("invalid ingress fingerprint")
        return Config(interface, ip, port, label, fingerprint)

    @property
    def hostname(self) -> str:
        return self.label + ".local"

    @property
    def instance(self) -> str:
        return self.label


class Publication(Protocol):
    def established(self) -> bool: ...
    def close(self) -> None: ...


def interface_index(config: Config) -> int:
    """Read only local interface state; no shell, route change or wildcard."""
    index = socket.if_nametoindex(config.interface)
    # iproute2 JSON is stable on supported distro releases. Explicit interface
    # means output is bounded in practice; enforce a hard post-read size limit.
    proc = subprocess.run(
        ["/usr/sbin/ip", "-j", "-4", "address", "show", "dev", config.interface],
        check=True, capture_output=True, timeout=2, env={"PATH": "/usr/sbin:/usr/bin"},
    )
    if len(proc.stdout) > 65536:
        raise ValueError("interface data too large")
    rows = json.loads(proc.stdout)
    if not isinstance(rows, list) or len(rows) != 1:
        raise ValueError("interface absent")
    item = rows[0]
    flags = item.get("flags", [])
    if item.get("ifindex") != index or "UP" not in flags or "MULTICAST" not in flags or "LOOPBACK" in flags:
        raise ValueError("interface unsuitable")
    if not any(
        a.get("family") == "inet" and a.get("local") == str(config.address)
        and a.get("scope") == "global" and not a.get("tentative", False)
        for a in item.get("addr_info", [])
    ):
        raise ValueError("selected listener address not assigned")
    return index


def leaf_reachable(config: Config) -> bool:
    """Read the presented TLS leaf on the explicitly verified local interface.

    This is a host liveness check, not a client trust bypass. No HTTP request,
    credential or other application bytes are sent. The real native client
    validates the leaf and its lifetime on every connection.
    """
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    context.check_hostname = False
    context.verify_mode = ssl.CERT_NONE
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    with socket.create_connection((str(config.address), config.port), timeout=2) as connection:
        with context.wrap_socket(connection, server_hostname=config.hostname) as tls:
            certificate = tls.getpeercert(binary_form=True)
            return bool(certificate) and hmac.compare_digest(
                hashlib.sha256(certificate).hexdigest(), config.fingerprint
            )


class AvahiPublication:
    """One private system-bus connection owns one entry group.

    A process exit/disconnect causes Avahi to remove the records. We use
    explicit interface/protocol and never use AVAHI_IF_UNSPEC or wide-area DNS.
    """
    def __init__(self, config: Config, index: int):
        import dbus  # distro python3-dbus; imported only in real host adapter

        if index <= 0:
            raise ValueError("specific interface index required")
        self.bus = dbus.SystemBus(private=True)
        self.group = None
        try:
            server = dbus.Interface(self.bus.get_object(AVAHI, "/", introspect=False), AVAHI + ".Server")
            version = str(server.GetVersionString(timeout=CALL_TIMEOUT, signature=""))
            if not re.fullmatch(r"avahi 0\.8(?:[+-][A-Za-z0-9.+~-]+)?", version):
                raise RuntimeError("unqualified Avahi protocol version")
            if int(server.GetState(timeout=CALL_TIMEOUT, signature="")) != SERVER_RUNNING:
                raise RuntimeError("Avahi unavailable")
            group_path = server.EntryGroupNew(timeout=CALL_TIMEOUT, signature="")
            self.group = dbus.Interface(self.bus.get_object(AVAHI, group_path, introspect=False), GROUP)
            self.group.AddAddress(index, IPV4, PUBLISH_NO_REVERSE | PUBLISH_USE_MULTICAST,
                                  config.hostname, str(config.address),
                                  signature="iiuss", timeout=CALL_TIMEOUT)
            self.group.AddService(index, IPV4, PUBLISH_NO_COOKIE | PUBLISH_USE_MULTICAST,
                                  config.instance, SERVICE_TYPE, "local", config.hostname,
                                  config.port, [dbus.ByteArray(b"v=1")],
                                  signature="iiussssqaay", timeout=CALL_TIMEOUT)
            self.group.Commit(signature="", timeout=CALL_TIMEOUT)
            deadline = time.monotonic() + 4
            while True:
                state = int(self.group.GetState(signature="", timeout=CALL_TIMEOUT))
                if state == GROUP_ESTABLISHED:
                    break
                if state != GROUP_REGISTERING or time.monotonic() >= deadline:
                    raise RuntimeError("Avahi publication not established")
                time.sleep(0.1)
        except BaseException:
            self.close()
            raise

    def established(self) -> bool:
        return self.group is not None and int(self.group.GetState(signature="", timeout=CALL_TIMEOUT)) == GROUP_ESTABLISHED

    def close(self) -> None:
        group, self.group = self.group, None
        try:
            if group is not None:
                group.Free(signature="", timeout=CALL_TIMEOUT)
        except Exception:
            pass
        finally:
            # Disconnect ownership even if Free fails or daemon restarts.
            self.bus.close()


class Supervisor:
    def __init__(self, config: Config,
                 locate: Callable[[Config], int] = interface_index,
                 probe: Callable[[Config], bool] = leaf_reachable,
                 publish: Callable[[Config, int], Publication] = AvahiPublication):
        self.config, self.locate, self.probe, self.publish = config, locate, probe, publish
        self.active: Publication | None = None
        self.index: int | None = None
        self.status = "starting"

    def _status(self, value: str) -> None:
        if value != self.status:
            self.status = value
            LOG.info("discovery %s", value)  # no private addresses or trust material

    def withdraw(self) -> None:
        active, self.active = self.active, None
        self.index = None
        if active is not None:
            try:
                active.close()
            except Exception:
                LOG.warning("discovery withdrawal failed; host should stop worker")

    def step(self) -> None:
        """On every iteration, check the actual listener and interface again.
        Address/ifindex changes withdraw; collision/daemon failure never silently
        renames a trusted server or advertises another address.
        """
        try:
            index = self.locate(self.config)
            if index <= 0 or not self.probe(self.config):
                self.withdraw()
                self._status("listener_unavailable")
                return
            if self.active is not None and (self.index != index or not self.active.established()):
                self.withdraw()
            if self.active is None:
                self.active = self.publish(self.config, index)
                self.index = index
                if not self.active.established():
                    self.withdraw()
                    self._status("unavailable")
                    return
            self._status("advertising")
        except Exception:
            self.withdraw()
            self._status("unavailable")

    def run(self, stop: threading.Event) -> None:
        try:
            while not stop.is_set():
                self.step()
                stop.wait(INTERVAL)
        finally:
            self.withdraw()
            self._status("stopped")


def main() -> int:
    parser = argparse.ArgumentParser(description="Explicit optional LAN DNS-SD publisher")
    parser.add_argument("--interface", required=True)
    parser.add_argument("--address", required=True)
    parser.add_argument("--port", required=True, type=int)
    parser.add_argument("--label", required=True)
    parser.add_argument("--fingerprint", required=True, help="public SHA-256 DER leaf pin from host install state")
    args = parser.parse_args()
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(message)s")
    try:
        config = Config.parse(args.interface, args.address, args.port, args.label, args.fingerprint)
    except ValueError:
        LOG.error("invalid discovery configuration")
        return 2
    stop = threading.Event()
    for sig in (signal.SIGINT, signal.SIGTERM):
        signal.signal(sig, lambda *_: stop.set())
    Supervisor(config).run(stop)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
