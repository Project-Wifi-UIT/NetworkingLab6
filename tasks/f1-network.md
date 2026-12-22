# F1 • TCP, reconnect and image transfer

Work on `feature/f1-network` and open a PR into `main`.

Own Shared/, Server/Program.cs, Server/F1_Network/, Client/F1_Network/ and Checks/Program.cs (paths relative to ClinicSystem/).

- [ ] Extract a reusable TCP client. Serialize refresh and command updates so late snapshots cannot overwrite newer state. Add timeouts, reconnect and resend outstanding requests with their original IDs. Agree on new request fields with F2–F4 first.
- [ ] Implement chunked uploads and downloads with transfer IDs on separate connections. Pass completed file references to F4. Test fragmented frames and interrupted transfers.
- [ ] D4–D6. Five windows reconnect after a forced restart. Transfer a ≥2 MB image while P1 calls tickets. Compare original, stored and downloaded files using Get-FileHash.
- [ ] Include test evidence and any remaining gaps in the PR. Use synthetic data only.
