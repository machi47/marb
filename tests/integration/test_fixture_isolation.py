"""Regression checks for CI fixture routing and executable classification."""
import copy
from pathlib import Path
import sys
import unittest

from build import marb_ci


class OwnerFailureTests(unittest.TestCase):
    def test_bounded_owner_error(self):
        sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "build"))
        from provider_diagnostics import owner_exit_category
        self.assertEqual("provider_http:POST:Startup/Configuration:400",
                         owner_exit_category("FAIL: provider HTTP POST Startup/Configuration: 400"))
        self.assertEqual("fixture protocol/IO RuntimeError", owner_exit_category("FAIL: fixture protocol/IO RuntimeError"))
        self.assertEqual("owner_fixture_failed", owner_exit_category("FAIL: provider HTTP GET Users/secret-value: 401"))
        self.assertEqual("owner_exit", owner_exit_category(1))


class FixtureClassificationTests(unittest.TestCase):
    def test_standalone_baseline_is_not_xunit(self):
        path = 'tests/e2e/Marb.FixtureBaseline/Marb.FixtureBaseline.csproj'
        entry, = marb_ci.project_inventory([path])
        self.assertFalse(entry['test'])
        self.assertFalse(entry['xunitNative'])


@unittest.skipUnless(sys.platform == 'linux', 'Provider fixture runs on Linux')
class InternalBridgeTests(unittest.TestCase):
    def setUp(self):
        root = Path(__file__).resolve().parents[2]
        sys.path.insert(0, str(root / 'tests/e2e'))
        from nextcloud_gateway import internal_provider_address
        self.address = internal_provider_address
        self.fixture = 'marb-files-ci-fixture'
        self.name = self.fixture + '-network'
        self.web = self.fixture + '-web'
        self.net = {'Name': self.name, 'Id': 'bridge-id', 'Driver': 'bridge', 'Internal': True,
                    'Labels': {'org.marb.files-fixture': self.fixture},
                    'IPAM': {'Config': [{'Subnet': '172.30.0.0/24'}]}, 'Containers': {}}
        self.containers = []
        for suffix, address in [('db', '172.30.0.2'), ('web', '172.30.0.3')]:
            self.net['Containers'][suffix] = {'IPv4Address': address + '/24'}
            self.containers.append({'Id': suffix, 'Name': '/' + self.fixture + '-' + suffix,
                'State': {'Running': True}, 'Config': {'Labels': {'org.marb.files-fixture': self.fixture}},
                'HostConfig': {'PortBindings': {}}, 'NetworkSettings': {'Ports': {'80/tcp': None},
                    'Networks': {self.name: {'IPAddress': address, 'Gateway': '', 'NetworkID': 'bridge-id'}}}})

    def resolve(self, network=None, containers=None):
        return self.address([self.net if network is None else network],
                            self.containers if containers is None else containers,
                            self.fixture, self.name, self.web)

    def test_owned_internal_bridge(self):
        self.assertEqual('172.30.0.3', self.resolve())

    def test_external_or_extra_member_refused(self):
        for change in ('external', 'extra', 'label'):
            with self.subTest(change=change):
                net = copy.deepcopy(self.net)
                if change == 'external': net['Internal'] = False
                elif change == 'extra': net['Containers']['other'] = {}
                else: net['Labels'] = {}
                with self.assertRaises(RuntimeError): self.resolve(network=net)

    def test_published_port_and_external_route_refused(self):
        for change in ('publish', 'second', 'gateway', 'address'):
            with self.subTest(change=change):
                containers = copy.deepcopy(self.containers)
                settings = containers[1]['NetworkSettings']
                if change == 'publish': settings['Ports']['80/tcp'] = [{'HostPort': '8000'}]
                elif change == 'second': settings['Networks']['other'] = {}
                elif change == 'gateway': settings['Networks'][self.name]['Gateway'] = '172.30.0.1'
                else: settings['Networks'][self.name]['IPAddress'] = '8.8.8.8'
                with self.assertRaises(RuntimeError): self.resolve(containers=containers)
