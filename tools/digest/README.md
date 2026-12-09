# Production Digest Tools

Python 3.9+ compatible, stdlib only.

- `gen_sites.py`: Scans C# sources to generate `log_sites.json` and `known_content.json`.
- `log_sites.json` / `known_content.json`: Generated call-site templates and known game content.
- `sitematch.py`: Matches log messages against `log_sites.json` templates (`match_line`).
- `privacy.py`: Fail-closed leak detector (`find_leaks`) checked before posting any digest.
- `post.py`: Builds the digest and posts it to the "Prod health" issue (docs/hosting.md#daily-prod-digest).
- `fixtures/`: Synthetic log/DB fixtures (`fake_identities.json`, `make_fake_db.py`).
- `test_sitematch.py` / `test_privacy.py`: Unit tests for site matching and privacy leak detection.

Run tests from the repo root:
```bash
python3 -m unittest discover -s tools/digest -p "test_*.py"
```
