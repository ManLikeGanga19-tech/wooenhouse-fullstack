// Address checks for the dashboard compose form. Resend rejects anything that
// isn't "user@domain.tld" or "Name <user@domain.tld>" with a 422, so catch it
// before sending.

/** "a@x.com, b@y.com; Name <c@z.com>" → trimmed entries, no empties. */
export function splitAddresses(value: string): string[] {
  return value.split(/[,;]/).map(s => s.trim()).filter(Boolean);
}

/** True for "user@domain.tld" or "Name <user@domain.tld>". */
export function isEmailAddress(value: string): boolean {
  const m = value.match(/^[^<>]*<([^<>]+)>$/);
  const addr = (m ? m[1] : value).trim();
  return /^[^\s@<>,;]+@[^\s@<>,;]+\.[^\s@<>,;]{2,}$/.test(addr);
}
