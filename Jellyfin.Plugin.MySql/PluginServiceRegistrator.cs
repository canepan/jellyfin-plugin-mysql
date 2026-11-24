// Obsolete. The plugin no longer registers an IHostedService (it crashed the
// host with "BadImageFormatException: Bad IL range" on some runtimes). The
// user-link repair now runs from the database provider (UserLinkConsistency).
// Safe to `git rm` this file.
