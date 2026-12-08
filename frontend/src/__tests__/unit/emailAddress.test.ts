import { isEmailAddress, splitAddresses } from "@/lib/email-address";

describe("splitAddresses", () => {
  it("splits on commas and semicolons, trims, drops empties", () => {
    expect(splitAddresses(" a@x.com, b@y.co.ke ;; Name <c@z.com>, ")).toEqual([
      "a@x.com", "b@y.co.ke", "Name <c@z.com>",
    ]);
  });
  it("returns nothing for a blank field", () => {
    expect(splitAddresses("   ")).toEqual([]);
  });
});

describe("isEmailAddress", () => {
  it.each(["ericabuto@gmail.com", "info@woodenhouseskenya.com", "Eric Abuto <ericabuto@gmail.com>"])(
    "accepts %s", v => expect(isEmailAddress(v)).toBe(true));

  it.each(["test", "test@", "@gmail.com", "user@localhost", "a b@x.com", "Name <test>"])(
    "rejects %s", v => expect(isEmailAddress(v)).toBe(false));
});
