"""Recovery decision and durable intent tests; no real Docker daemon required."""
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from test_host import h

SERVICES = {'core-db': {}, 'photos-db': {}, 'immich-server': {'depends_on': {'photos-db': {}}},
            'jellyfin': {}}
HEALTHY = {'state': 'running', 'health': 'healthy'}


def report(**changes):
    rows = {name: dict(HEALTHY) for name in SERVICES}
    rows.update(changes)
    return {'services': rows, 'ready': all(row == HEALTHY for row in rows.values())}


class RecoveryTests(unittest.TestCase):
    def test_dependency_order_and_single_action(self):
        r = report(**{'photos-db': {'state': 'exited', 'health': ''}, 'immich-server': {'state': 'missing', 'health': ''}})
        journal, action = h.recovery_plan(r, SERVICES, {}, 100)
        self.assertEqual(action, ('photos-db', 'start'))
        self.assertEqual(journal['immich-server']['attempts'], 0)
        journal, action = h.recovery_plan(r, SERVICES, journal, 101)
        self.assertIsNone(action)
        journal, action = h.recovery_plan(report(**{'immich-server': {'state': 'missing', 'health': ''}}), SERVICES, journal, 102)
        self.assertEqual(action, ('immich-server', 'start'))

    def test_exponential_budget_stable_reset(self):
        bad = report(jellyfin={'state': 'exited', 'health': ''})
        j = {}
        for now, next_at in ((100,160), (160,280), (280,520)):
            j, action = h.recovery_plan(bad, SERVICES, j, now)
            self.assertEqual(action, ('jellyfin','start'))
            self.assertEqual(j['jellyfin']['next'], next_at)
        j, action = h.recovery_plan(bad, SERVICES, j, 1000)
        self.assertIsNone(action)
        j, _ = h.recovery_plan(report(), SERVICES, j, 1001)
        j, action = h.recovery_plan(bad, SERVICES, j, 1100)
        self.assertIsNone(action)
        j, _ = h.recovery_plan(report(), SERVICES, j, 1101)
        j, _ = h.recovery_plan(report(), SERVICES, j, 1401)
        j, action = h.recovery_plan(bad, SERVICES, j, 1402)
        self.assertEqual(action, ('jellyfin','start'))

    def test_unhealthy_running_db_never_restarted_and_app_waits(self):
        unhealthy = {'state': 'running', 'health': 'unhealthy'}
        r = report(**{'core-db': unhealthy, 'jellyfin': unhealthy})
        j, a = h.recovery_plan(r, SERVICES, {}, 100)
        self.assertIsNone(a)
        j, a = h.recovery_plan(r, SERVICES, j, 219)
        self.assertIsNone(a)
        j, a = h.recovery_plan(r, SERVICES, j, 220)
        self.assertEqual(a, ('jellyfin','restart'))
        self.assertEqual(j['core-db']['attempts'], 0)

    def test_starting_restarting_dead_paused_not_touched(self):
        r = report(**{'core-db': {'state':'running','health':'starting'}, 'photos-db': {'state':'restarting','health':''},
                      'immich-server': {'state':'dead','health':''}, 'jellyfin': {'state':'paused','health':''}})
        j, a = h.recovery_plan(r, SERVICES, {}, 0)
        self.assertIsNone(a)
        _, a = h.recovery_plan(r, SERVICES, j, 1000)
        self.assertIsNone(a)

    def test_starting_does_not_count_as_persistent_unhealthy(self):
        j, _ = h.recovery_plan(report(jellyfin={'state':'running','health':'starting'}), SERVICES, {}, 100)
        bad = report(jellyfin={'state':'running','health':'unhealthy'})
        j, a = h.recovery_plan(bad, SERVICES, j, 1000)
        self.assertIsNone(a)
        _, a = h.recovery_plan(bad, SERVICES, j, 1120)
        self.assertEqual(a, ('jellyfin','restart'))

    def test_journal_rejects_clock_regression_and_foreign_service(self):
        j, _ = h.recovery_plan(report(), SERVICES, {}, 100)
        with self.assertRaises(h.HostError):
            h.recovery_plan(report(), SERVICES, j, 99)
        with self.assertRaises(h.HostError):
            h.recovery_plan(report(), SERVICES, {'foreign': {}}, 100)


@unittest.skipUnless(os.geteuid() == 0, 'root-only synthetic intent tests')
class IntentTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='marb-intent-', dir='/root')
        self.addCleanup(self.temp.cleanup)
        self.host = object.__new__(h.Host)
        self.host.root = Path(self.temp.name)
        self.host.config = {'id':'a'*32, 'images':{'test':{}}}
        self.host.services = SERVICES
        self.addCleanup(patch.stopall)
        patch.object(self.host,'validate').start()
        patch.object(self.host,'gateway_quiescent').start()

    def test_stop_disables_recovery_even_when_docker_fails(self):
        self.host.intent(True)
        with patch.object(self.host,'compose',side_effect=h.HostError('failure')):
            with self.assertRaises(h.HostError):
                self.host.stop()
        self.assertEqual(h.read_private(self.host.root/'run-intent.json')['active'], False)
        with patch.object(self.host,'health') as health:
            with self.assertRaises(h.HostError):
                self.host.reconcile()
            health.assert_not_called()

    def test_attempt_persisted_before_docker_and_not_repeated_on_failure(self):
        self.host.intent(True)
        r = report(jellyfin={'state':'exited','health':''})
        with patch.object(self.host,'health',return_value=r), patch.object(self.host,'compose',side_effect=h.HostError('failure')) as cmd:
            with self.assertRaises(h.HostError):
                self.host.reconcile(clock=lambda:100)
            self.assertEqual(h.read_private(self.host.root/'recovery.json')['jellyfin']['attempts'],1)
            self.assertEqual(self.host.reconcile(clock=lambda:101), r)
            self.assertEqual(cmd.call_count,1)
            self.assertEqual(cmd.call_args.args,('up','-d','--no-deps','--no-build','--pull','never','jellyfin'))

    def test_missing_or_foreign_intent_fails_closed(self):
        with patch.object(self.host,'health') as health:
            with self.assertRaises(h.HostError):
                self.host.reconcile()
            h.save(self.host.root/'run-intent.json', {'id':'b'*32,'active':True})
            with self.assertRaises(h.HostError):
                self.host.reconcile()
            health.assert_not_called()
