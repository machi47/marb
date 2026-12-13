import subprocess
import unittest
from unittest.mock import patch

import qualify_core_role as role


class RoleDiagnosticTests(unittest.TestCase):
    def test_only_sqlstate_not_raw_message(self):
        r = subprocess.CompletedProcess([], 3, 'sensitive SQL output', 'psql:<stdin>:4: ERROR:  42601\nsecret=never-print')
        result = role.diagnostic('migration:marb_authorization/003.sql', r)
        self.assertEqual(result, 'migration:marb_authorization/003.sql: exit=3; SQLSTATE=42601')
        for value in ('ERROR: password=secret', 'ERROR: 42501\nERROR: 42601', 'ERROR: 42501 additional data', ''):
            self.assertEqual(role.sqlstate(value),'unavailable')

    def test_expected_denial_requires_correct_sqlstate(self):
        for code, stderr in [(0,'ERROR: 42501'), (3,'ERROR: 42601'), (2,'FATAL: 28P01'), (3,'')]:
            with self.assertRaises(RuntimeError):
                role.expect_denied(subprocess.CompletedProcess([],code,'',stderr),'deny:create')
        role.expect_denied(subprocess.CompletedProcess([],3,'','ERROR: 42501'),'deny:create')

    def test_sql_uses_atomic_file_input_and_redacted_psql_mode(self):
        with patch.object(role,'docker') as docker:
            role.sql('fixture','SELECT 1;','migration:core',migrator=True)
            cmd = docker.call_args.args[-1]
            self.assertIn('VERBOSITY=sqlstate',cmd)
            self.assertIn('-1 -f -',cmd)
            self.assertIn('MARB_DB_MIGRATOR_PASSWORD',cmd)
            self.assertEqual(docker.call_args.kwargs['stage'],'migration:core')
            self.assertEqual(docker.call_args.kwargs['input'],'SELECT 1;')

    def test_docker_failure_redacts_stderr_and_argv(self):
        r = subprocess.CompletedProcess(['secret'],3,'private','ERROR: 42501\nraw secret')
        with patch.object(role.subprocess,'run',return_value=r):
            with self.assertRaisesRegex(RuntimeError,r'^deny:create: exit=3; SQLSTATE=42501$'):
                role.docker('exec','secret',stage='deny:create')
        with patch.object(role.subprocess,'run',side_effect=subprocess.TimeoutExpired(['secret'],1)):
            with self.assertRaisesRegex(RuntimeError,r'^fixture:start: TimeoutExpired$'):
                role.docker('start','secret',stage='fixture:start')
