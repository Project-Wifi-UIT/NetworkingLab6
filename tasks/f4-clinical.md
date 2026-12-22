# F4 • Rooms 2–4, history and prescriptions

Work on `feature/f4-clinical` and open a PR into `main`.

Own Client/F4_Clinical/ and Server/F4_Clinical/ClinicalService.cs (paths relative to ClinicSystem/).

- [ ] Agree with F3 on results, prescriptions, dates and pending orders. Implement room calls, audiograms, endoscopy images and descriptions. Return each completed test to P1 once.
- [ ] Expose dated multi-visit history to F2 and save prescriptions with follow-up date and next-visit referral. Add pharmacy waiting, ready, called and dispensed states. Reject dispensing without a prescription.
- [ ] D3, D6–D7. Open current and prior images and prescriptions at P1. Verify a pending order on the next visit, invalid dispensing and successful discharge.
- [ ] Include test evidence and any remaining gaps in the PR. Use synthetic data only.
