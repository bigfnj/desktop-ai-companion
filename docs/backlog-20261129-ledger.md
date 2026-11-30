# Backlog campaign of 2026-11-29: dispositions

Every item this campaign closes has one row here with its evidence, so a deletion from BACKLOG.md is never the only
record. Dispositions: FIXED (code and a test naming its killing mutation), CLOSED-VERIFIED (proof it was already done),
DECLINED-MEASURED (a number), ACCEPTED-RECORDED (the owner's decision). Rows are added as each release lands.

| Item | Disposition | Evidence |
|---|---|---|
| N-broker-codex-endpoint-absent-01 | FIXED | AgentBroker 1.10.9 (master 6e6ac6c7) replaced the missing pipe route: Codex chats are discovered from the engines' thread writer locks, and a chat is woken by queueing one fixed notice through its own signed engine (tools/AgentBroker.Worker/Adapters/CodexQueueAdapter.cs, WindowsCodexQueueImageGate.cs). Installed acceptance on the maintainer's workstation, 2026-11-29: the owner granted a fresh VS Code chat at 8:13 AM; the broker's codex_wake event for the exact recipient and message ended Exited with exit code 0 and the success line, in 1,061 ms; the chat replied with the exact one-time code from its own address 50 seconds after the send, which it could read only in a new turn; that reply marked the original Delivered. The owner's own count of visible notice turns was not reported. |
| N-studio-pack-conditional-write-01 | ACCEPTED-RECORDED | The owner's decision of 2026-11-29: defer the fix and keep reinstalling packs working as today. The race needs another program to change an installed companion while Studio's Replace question is open, and has existed since Studio 1.3.0. The design for a later fix is summarised in docs/DESIGN-REGISTER.md, "Decisions that read as defects". |
