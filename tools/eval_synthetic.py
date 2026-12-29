#!/usr/bin/env python3
"""Recall of the deployed Presidio registry on synthetic identifiers (Faker + libphonenumber example numbers).

Usage: pip install faker phonenumbers requests; python tools/eval_synthetic.py http://127.0.0.1:3000
Scores pattern recognizers only. Person names need a labelled corpus from your own documents.
"""
import random
import sys

import phonenumbers as pn
import requests
from faker import Faker

URL = sys.argv[1].rstrip("/") + "/analyze"
THRESHOLD = 0.4  # the highest MinimumConfidence the service accepts
N = 200
random.seed(7)
Faker.seed(7)
fake = Faker()
us = Faker("en_US")

TEMPLATES = ["{}", "Reference: {} on file.", "Please use {} for this claim.", "يرجى استخدام {} لهذه المطالبة."]


def phone(region, style):
    number = pn.example_number_for_type(region, pn.PhoneNumberType.MOBILE)
    return pn.format_number(number, style)


GENERATORS = {
    "EMAIL_ADDRESS": lambda: fake.email(),
    "CREDIT_CARD": lambda: fake.credit_card_number(),
    "IBAN_CODE": lambda: fake.iban(),
    "US_SSN": lambda: us.ssn(),
    "PHONE_NUMBER international": lambda: phone(random.choice(["AE", "SA", "US", "GB", "IN"]),
                                                pn.PhoneNumberFormat.INTERNATIONAL),
    "PHONE_NUMBER national": lambda: phone(random.choice(["AE", "SA", "US", "GB", "IN"]),
                                           pn.PhoneNumberFormat.NATIONAL),
}

session = requests.Session()
session.trust_env = False
for name, generate in GENERATORS.items():
    entity, missed = name.split()[0], []
    for _ in range(N):
        value, template = generate(), random.choice(TEMPLATES)
        text = template.format(value)
        language = "ar" if template.startswith("يرجى") else "en"
        found = session.post(URL, json={"text": text, "language": language, "score_threshold": THRESHOLD},
                             timeout=30).json()
        covered = set()
        for item in found:
            covered.update(range(item["start"], item["end"]))
        start = text.index(value)
        if not all(i in covered for i in range(start, start + len(value)) if text[i].isalnum()):
            missed.append(value)
    print(f"{name:28s} recall {1 - len(missed) / N:6.1%}  e.g. missed: {missed[:3]}")
