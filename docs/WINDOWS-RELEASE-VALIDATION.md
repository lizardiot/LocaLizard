# Windows release validation matrix

The GitHub Actions Windows runner validates compilation, smoke tests, PowerShell syntax/contracts, and the synthetic DISM WIM integration test. It does not contain the project's licensed Windows IoT LTSC ISO media and cannot establish successful installation on physical hardware.

Before declaring an ISO build fully validated, run this matrix on licensed media available to the project team. Keep original media unchanged and use disposable virtual machines.

| Dimension | Required cases | Evidence to record |
|---|---|---|
| Windows media | Each supported licensed LTSC build family; WIM and ESD install sources; include split-WIM when available | ISO SHA-256, source edition, build/revision, image index, architecture, WIM/ESD type |
| Firmware | BIOS/Generation 1 and UEFI/Generation 2 | VM settings, boot outcome, Setup screen result |
| Setup | Russian and original source language paths where applicable | Setup UI language, keyboard selection, error logs |
| OOBE | New local test account; configured language and region | First-user display language, formats, keyboard layout |
| WinRE | Recovery environment opened from the installed test image | WinRE language, keyboard and recovery tools |
| Servicing | Language Pack, FOD, updates, drivers and unattend options, each both absent and present where supported | CBS/DISM logs, package identities, signature results, JSON audit |
| Failure recovery | Cancel during copy and during DISM; simulate insufficient disk space | Journal state, mounted-image inventory, temporary files, cleanup result |
| Repeatability | Repeat the same plan and then change one update/package | Build manifest diff, hashes, input inventory, output validation |

For every run, attach the generated `.localization-audit.json`, DISM/CBS logs, VM console evidence, and a short operator note. Record unavailable cases as **not run**, not as passed. A valid ISO structure or a successful CI build is not proof of installation compatibility.

No licensed ISO is stored in this repository or uploaded to GitHub Actions by this workflow.
