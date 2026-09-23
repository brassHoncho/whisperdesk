"""Exact App content configuration and reviewed notice identity; not MSIX acceptance."""
import hashlib
from pathlib import Path
import unittest
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
PROJECT = ROOT / "src" / "WhisperDesk.App" / "WhisperDesk.App.csproj"
NOTICE = ROOT / "docs" / "THIRD_PARTY_NOTICES_LICENSE_STORAGE.md"
SOURCE = "../../docs/THIRD_PARTY_NOTICES_LICENSE_STORAGE.md"
DESTINATION = "Notices/THIRD_PARTY_NOTICES_LICENSE_STORAGE.md"

class LicenseNoticeMappingTests(unittest.TestCase):
    def test_notice_is_explicit_unconditional_output_and_publish_content(self):
        project = ET.parse(PROJECT).getroot()
        matches = [
            (group, item)
            for group in project.findall("ItemGroup")
            for item in group.findall("Content")
            if item.get("Include", "").replace(chr(92), "/") == SOURCE
        ]
        self.assertEqual(len(matches), 1)
        group, item = matches[0]
        self.assertFalse(group.get("Condition"))
        self.assertFalse(item.get("Condition"))
        self.assertEqual(item.get("Link", "").replace(chr(92), "/"), DESTINATION)
        self.assertEqual(item.get("CopyToOutputDirectory"), "PreserveNewest")
        self.assertEqual(item.get("CopyToPublishDirectory"), "PreserveNewest")

    def test_notice_is_the_complete_reviewed_document(self):
        payload = NOTICE.read_bytes().replace(b"\r\n", b"\n")
        self.assertEqual(len(payload), 80372)
        self.assertEqual(
            hashlib.sha256(payload).hexdigest(),
            "4215883286a955ba2db0c59f338ad9228aa723b17d0333ac2361282bf4de8850",
        )

if __name__ == "__main__":
    unittest.main()
