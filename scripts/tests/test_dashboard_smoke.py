import hashlib
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

spec = importlib.util.spec_from_file_location("dashboard_smoke", Path(__file__).parents[1] / "dashboard-smoke.py")
smoke = importlib.util.module_from_spec(spec)
spec.loader.exec_module(smoke)


class TagRecordsTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.ledger = Path(directory.name) / "meta-tagger-state.json"

    def test_replays_records_and_cursor_after_snapshot(self):
        snapshot = ('{"items":{"other":{"itemId":"other","itemPath":"café"}},'
                    '"runCursors":{"apply":{"pendingItemIds":["movie","next"],"nextIndex":0},'
                    '"preview":{"pendingItemIds":["other"],"nextIndex":0}}}').encode("utf-8")
        frame = checkpoint(len(snapshot), {"itemId": "movie", "lastAppliedTags": ["meta:genre:drama"]},
                           {"profileKey": "apply", "nextIndex": 1})
        self.ledger.write_bytes(snapshot + frame)

        state = smoke.read_tag_records(self.ledger)

        self.assertEqual({"itemId": "other", "itemPath": "café"}, state["items"]["other"])
        self.assertEqual(["meta:genre:drama"], state["items"]["movie"]["lastAppliedTags"])
        self.assertEqual({"pendingItemIds": ["movie", "next"], "nextIndex": 1}, state["runCursors"]["apply"])
        self.assertEqual({"pendingItemIds": ["other"], "nextIndex": 0}, state["runCursors"]["preview"])

    def test_reads_legacy_snapshot_with_zero_filled_tail_and_no_cursors(self):
        self.ledger.write_bytes(b'{"items":{"movie":{"lastAppliedTags":["meta:genre:drama"]}}}' + b"\0\0")

        self.assertEqual({"items": {"movie": {"lastAppliedTags": ["meta:genre:drama"]}}},
                         smoke.read_tag_records(self.ledger))

    def test_replays_single_item_checkpoint_before_interrupted_append(self):
        snapshot = b'{"items":{}}'
        committed = checkpoint(len(snapshot), {"itemId": "movie", "lastAppliedTags": ["meta:genre:drama"]})
        later = checkpoint(len(snapshot + committed), {"itemId": "later", "lastAppliedTags": ["meta:genre:action"]})
        for tail in [b"\0\0", later[:-1] + b"\0\0"]:
            with self.subTest(tail=tail):
                self.ledger.write_bytes(snapshot + committed + tail)

                self.assertEqual({"items": {"movie": {"itemId": "movie", "lastAppliedTags": ["meta:genre:drama"]}}},
                                 smoke.read_tag_records(self.ledger))

    def test_rejects_complete_frame_with_invalid_checksum(self):
        snapshot = b'{"items":{}}'
        frame = checkpoint(len(snapshot), {"itemId": "movie", "lastAppliedTags": ["meta:genre:drama"]})
        self.ledger.write_bytes(snapshot + frame.replace(b"meta:genre:drama", b"meta:genre:action"))

        with self.assertRaisesRegex(ValueError, "checkpoint checksum"):
            smoke.read_tag_records(self.ledger)

    def test_rejects_misaligned_frame_with_valid_checksum(self):
        snapshot = b'{"items":{}}'
        self.ledger.write_bytes(snapshot + checkpoint(0, {"itemId": "movie"}))

        with self.assertRaisesRegex(ValueError, "checkpoint offset"):
            smoke.read_tag_records(self.ledger)


def checkpoint(offset, record, cursor=None):
    payload = json.dumps({"offset": offset, "records": [record], "cursor": cursor}).encode("utf-8")
    return b"\x1e" + hashlib.sha256(payload).hexdigest().upper().encode("ascii") + b" " + payload + b"\n"
