# Security policy

## Supported versions

Only the newest release gets security fixes.

## Report a vulnerability

Do not open a public issue for a security problem.

Report it privately on GitHub: open the repository's **Security** tab and choose **Report a vulnerability**. Include:

- what the problem is and what an attacker can do with it,
- the steps to reproduce it,
- your Windows version and the Bontot version.

The maintainer tries to answer within 7 days. When the problem is fixed, the release notes give you credit, unless you ask not to be named.

## Why this matters for Bontot

Bontot can run with admin rights ("Work above admin apps"). In that mode it starts other programs, reads files dropped on it and installs a Task Scheduler task. Problems in these areas are the most important to report, for example:

- a way to make the dock start a program with admin rights that the user did not choose,
- a way to change the logon task or `settings.ini` / `pins.txt` to run code with admin rights.
