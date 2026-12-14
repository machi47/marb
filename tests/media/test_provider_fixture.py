"""Pure tests of the disposable Docker topology proof. No Docker daemon required."""
import copy
import unittest
from provider_fixture import FixtureFailure, internal_address, diagnostic

NAME = "marb-media-fixture-test"
NET = NAME + "-net"
CID = "a" * 64
NID = "b" * 64


def fixture():
    network = [{"Name": NET, "Driver": "bridge", "Internal": True, "Id": NID,
                "Labels": {"marb.disposable.media": NAME},
                "Containers": {CID: {"IPv4Address": "172.21.0.2/16"}},
                "IPAM": {"Config": [{"Subnet": "172.21.0.0/16"}]}}]
    container = [{"Id": CID, "Config": {"Labels": {"marb.disposable.media": NAME}},
                  "State": {"Running": True}, "HostConfig": {"PortBindings": {}},
                  "NetworkSettings": {"Ports": {"8096/tcp": None}, "Networks": {
                      NET: {"IPAddress": "172.21.0.2", "NetworkID": NID, "Gateway": ""}}}}]
    return network, container


class TopologyTests(unittest.TestCase):
    def test_unpublished_owned_internal_network(self):
        n, c = fixture()
        self.assertEqual(internal_address(n,c,NAME,NET,CID),"172.21.0.2")

    def test_external_network_rejected(self):
        n,c = fixture()
        n[0]["Internal"] = False
        with self.assertRaises(FixtureFailure):
            internal_address(n,c,NAME,NET,CID)

    def test_additional_network_or_container_rejected(self):
        n,c = fixture()
        c[0]["NetworkSettings"]["Networks"]["extra"] = {}
        with self.assertRaises(FixtureFailure):
            internal_address(n,c,NAME,NET,CID)
        n,c = fixture()
        n[0]["Containers"]["other"] = {}
        with self.assertRaises(FixtureFailure):
            internal_address(n,c,NAME,NET,CID)

    def test_published_port_or_default_gateway_rejected(self):
        n,c = fixture()
        c[0]["HostConfig"]["PortBindings"]["8096/tcp"] = [{"HostIp":"127.0.0.1","HostPort":"9999"}]
        with self.assertRaises(FixtureFailure):
            internal_address(n,c,NAME,NET,CID)
        n,c = fixture()
        c[0]["NetworkSettings"]["Networks"][NET]["Gateway"] = "172.21.0.1"
        with self.assertRaises(FixtureFailure):
            internal_address(n,c,NAME,NET,CID)

    def test_address_and_ownership_mismatch(self):
        n,c = fixture()
        c[0]["NetworkSettings"]["Networks"][NET]["IPAddress"] = "172.22.0.2"
        with self.assertRaises(FixtureFailure):
            internal_address(n,c,NAME,NET,CID)
        n,c = fixture()
        c[0]["Config"]["Labels"]["marb.disposable.media"] = "other"
        with self.assertRaises(FixtureFailure):
            internal_address(n,c,NAME,NET,CID)

    def test_safe_diagnostics_are_categories_not_raw_secrets(self):
        self.assertEqual(diagnostic("manifest unknown; token=synthetic"),"image_manifest_unavailable")
        self.assertEqual(diagnostic("arbitrary private data"),"unclassified")


if __name__ == "__main__":
    unittest.main()
