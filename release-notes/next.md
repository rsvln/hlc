### Changed
- New Windows agent installations default to `C:\Program Files\HomeLabControlAgent`. Existing installations keep their configured path. If you move an agent, update its install path in HomeLabControl before the next deployment.
- The YAML editor keeps drafts when switching tabs and rejects saves over newer changes. Copy your edits before reloading the current configuration.

### Fixed
- Host access no longer expands to all hosts when an administrator clears the last individual selection. Showing a key affects only the selected agent and port.
- Automation fails a backup step with no eligible hosts. Failed SSH setup commands are reported, and unreadable automation history is preserved.
- Retained MQTT commands are ignored. Power Control refreshes on the UI dispatcher.
- Agent updates attempt recovery after a failed deployment and check service and API readiness. Installers check the target before removal. Interactive Linux installs read the requested path and port correctly.
- Monitoring retries after configuration errors. Relative paths resolve from the application directory under systemd.
- Power actions persist before scheduling and are cleared before execution. Windows dialogs support a single active RDP session. Linux power requests have a bounded wait.
- The agent uses the device type reported by smartctl, periodically reapplies the configured fan safety speed on sensor loss, and handles invalid spline points safely.
