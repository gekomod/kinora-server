# KINORA Server update manifest

Current release: 0.6.55

This package keeps SQLite as the only application database. Administrator credentials are stored in the SQLite `users` table; password values are persisted only as PBKDF2-SHA256 hashes. The first-run wizard creates the administrator account, then requires a separate login.
