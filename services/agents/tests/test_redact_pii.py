from __future__ import annotations

from kentops_agents.skills.redact_pii import is_valid_tckn, redact_pii


def test_valid_tckn_is_redacted() -> None:
    assert is_valid_tckn("10000000146") is True
    res = redact_pii("Vatandas TC: 10000000146 islem yapti.")
    assert "[REDACTED_TCKN]" in res.text
    assert "10000000146" not in res.text
    assert res.categories.get("tckn") == 1
    assert res.redacted_count == 1


def test_invalid_11_digit_number_is_not_redacted() -> None:
    assert is_valid_tckn("12345678901") is False
    res = redact_pii("Siparis numarasi: 12345678901")
    assert res.text == "Siparis numarasi: 12345678901"
    assert res.redacted_count == 0
    assert res.categories == {}


def test_all_pii_categories_and_counts() -> None:
    raw = (
        "IBAN: TR33 0006 1005 1978 6457 8413 26, "
        "email: ali.veli@ibb.istanbul, "
        "tel: 0532 123 45 67, "
        "ip: 192.168.1.10, "
        "plaka: 34 ABC 1234, "
        "tc: 10000000146"
    )
    res = redact_pii(raw)
    assert "[REDACTED_IBAN]" in res.text
    assert "[REDACTED_EMAIL]" in res.text
    assert "[REDACTED_PHONE]" in res.text
    assert "[REDACTED_IP]" in res.text
    assert "[REDACTED_PLATE]" in res.text
    assert "[REDACTED_TCKN]" in res.text
    assert res.categories == {
        "iban": 1,
        "email": 1,
        "phone": 1,
        "ipv4": 1,
        "plate": 1,
        "tckn": 1,
    }
    assert res.redacted_count == 6


def test_iso_timestamps_are_not_masked_as_plates() -> None:
    raw = "2026-12-11T07:30:01.079229+00:00 dep-418, 2026-12-11T14:32 deploy"
    res = redact_pii(raw)
    assert res.text == raw
    assert res.redacted_count == 0


def test_plate_next_to_punctuation_is_still_masked() -> None:
    res = redact_pii("vehicle.plate=34ABC123, plaka:06 TR 45: giris")
    assert res.categories == {"plate": 2}
