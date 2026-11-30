"""Host-only checks; no target imports, installs, network or runtime writes."""
import ast
import importlib.util
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
import real_bundle


class RealBundleTests(unittest.TestCase):
    def test_fixture_only_policy_has_five_static_tools(self):
        tree = ast.parse(real_bundle.POLICY)
        self.assertIn('NOT a default/product/release policy', ast.get_docstring(tree))
        call = tree.body[-1].value
        tools = ast.literal_eval(call.args[0])
        self.assertIsInstance(tools, tuple)
        self.assertEqual(len(set(tools)), 5)
        self.assertEqual(real_bundle.CHECKPOINT, 'fdc908353394')

    def test_profile_additions_are_owned_not_checkout(self):
        root = Path('/private/tmp/FIXTURE/bundle')
        profile = real_bundle.profile(root)
        self.assertIn('(literal "/private/tmp/FIXTURE/bundle")', profile)
        self.assertIn('(subpath "/private/tmp/FIXTURE/bundle/source")', profile)
        self.assertNotIn(str(Path.cwd()), profile)
        self.assertNotIn('/etc/apache2', profile)
        self.assertIn('(deny network*)', profile)
        self.assertIn('(deny file-write*)', profile)


if __name__ == '__main__':
    unittest.main()
