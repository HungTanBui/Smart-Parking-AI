"""Ngưỡng tự động chấp nhận (SRS > 90 %)."""
from tests.fakes import recognizer


def test_below_ninety_percent_needs_staff_even_without_corrections():
    r = recognizer([("51F-888.38", 0.85)]).execute(b"img")
    assert not r.accepted and r.needs_review and r.plate_candidate == "51F-888.38"
    assert recognizer([("51F-888.38", 0.93)]).execute(b"img").accepted
