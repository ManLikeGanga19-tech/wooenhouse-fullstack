import { addAttachments, isArchive, MAX_ATTACHMENTS } from "@/lib/email-attachments";

const file = (name: string, size = 10, type = "") => new File([new Uint8Array(size)], name, { type });

describe("isArchive", () => {
  it.each(["a.zip", "B.ZIP", "a.rar", "a.7z", "a.tar.gz", "a.tgz"])("blocks %s", name => {
    expect(isArchive(file(name))).toBe(true);
  });
  it("blocks by MIME type even without an extension", () => {
    expect(isArchive(file("download", 10, "application/zip"))).toBe(true);
  });
  it.each(["quote.pdf", "photo.jpg", "plan.docx", "budget.xlsx"])("allows %s", name => {
    expect(isArchive(file(name))).toBe(false);
  });
});

describe("addAttachments", () => {
  it("keeps files and images, rejects zips with a reason", () => {
    const { files, errors } = addAttachments([], [file("a.pdf"), file("b.png", 10, "image/png"), file("c.zip")]);
    expect(files.map(f => f.name)).toEqual(["a.pdf", "b.png"]);
    expect(errors[0]).toMatch(/c\.zip.*security/);
  });
  it("ignores the same file picked twice", () => {
    const a = file("a.pdf");
    expect(addAttachments([a], [file("a.pdf")]).files).toHaveLength(1);
  });
  it("caps the number of files", () => {
    const many = Array.from({ length: MAX_ATTACHMENTS + 2 }, (_, i) => file(`f${i}.txt`));
    const { files, errors } = addAttachments([], many);
    expect(files).toHaveLength(MAX_ATTACHMENTS);
    expect(errors).toHaveLength(1);
  });
  it("rejects files that would exceed the size cap", () => {
    const { files, errors } = addAttachments([], [file("big.pdf", 26 * 1024 * 1024)]);
    expect(files).toHaveLength(0);
    expect(errors[0]).toMatch(/25 MB/);
  });
});
