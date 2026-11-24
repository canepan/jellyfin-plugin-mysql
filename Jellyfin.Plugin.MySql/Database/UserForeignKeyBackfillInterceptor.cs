// Obsolete. Replaced by database triggers created in UserLinkConsistency.
// A SaveChangesInterceptor cannot keep the user-link columns in sync because
// EF owns the shadow foreign key value and resets it during save.
// Safe to `git rm` this file.
