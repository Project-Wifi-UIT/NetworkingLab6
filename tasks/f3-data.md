# F3 • SQLite, reception and recovery

Work on `feature/f3-data` and open a PR into `main`.

Own Server/F3_Data/ and Client/F3_Data/Reception.cs (paths relative to ClinicSystem/).

- [ ] Separate patients and visits. Add existing patient lookup, appointment time, pending referral routing and a ten-patient button. Persist a retryable batch with stable IDs. Show per-room status and position.
- [ ] Own schema migrations and dispatch. Commit each transition, queue cursor and request result together. Integrate F2 and F4 services. Supply count, duplicate and state reconciliation SQL.
- [ ] D3–D5 and D7. Restore 20 visits across six states in exact order. Retry a lost acknowledgement three times. Two desks plus restart must add exactly 20 unique tickets. Reconcile totals.
- [ ] Include test evidence and any remaining gaps in the PR. Use synthetic data only.
