// Obsolete. The repair logic moved to UserLinkConsistency, invoked from the
// database provider. A plugin-registered IHostedService crashes the Jellyfin
// host with "BadImageFormatException: Bad IL range" on some runtimes.
// Safe to `git rm` this file.
