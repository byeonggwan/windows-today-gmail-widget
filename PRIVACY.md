# Privacy Policy

Today Gmail Widget requests read-only access to Gmail (`https://www.googleapis.com/auth/gmail.readonly`) and your account email address (`openid email`) solely to display today's email headers (sender, subject, timestamp, and labels) on your local Windows desktop.

- **Local only**: All data stays on your device. Nothing is sent to any third-party server — the app communicates only with Google APIs (and GitHub Releases if you check for updates).
- **Minimal metadata**: The widget fetches only message headers (`From`, `Subject`, `Date`) and label metadata; email bodies and attachments are never downloaded or stored.
- **Encrypted tokens**: OAuth refresh tokens are stored locally in `%LOCALAPPDATA%\TodayGmail\accounts.json`, encrypted with Windows DPAPI for your current Windows user.
- **Revoke anytime**: Removing an account from the widget's right-click menu immediately deletes the local token and revokes access at Google.
