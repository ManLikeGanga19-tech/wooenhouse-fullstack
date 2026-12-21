// Mirrors backend MailAttachments: any file may be attached except archives.
// The server re-checks (including renamed zips by their bytes) — this is just
// so the admin hears "no" before waiting on an upload.

export const MAX_ATTACHMENTS = 10
export const MAX_ATTACHMENT_BYTES = 25 * 1024 * 1024

const ARCHIVE_EXTENSIONS = new Set([
  "zip", "zipx", "rar", "7z", "tar", "gz", "tgz", "bz2", "tbz", "tbz2",
  "xz", "txz", "lz", "lzma", "z", "zst", "cab", "arj", "lzh", "ace",
  "iso", "img", "dmg", "jar", "war", "apk", "xpi", "sitx",
])

const ARCHIVE_TYPES = new Set([
  "application/zip", "application/x-zip-compressed", "application/x-zip",
  "application/x-rar-compressed", "application/vnd.rar", "application/x-7z-compressed",
  "application/gzip", "application/x-gzip", "application/x-tar", "application/x-bzip2",
  "application/x-xz", "application/zstd", "application/java-archive",
])

export function isArchive(file: Pick<File, "name" | "type">): boolean {
  const ext = file.name.includes(".") ? file.name.split(".").pop()!.toLowerCase() : ""
  return ARCHIVE_EXTENSIONS.has(ext) || ARCHIVE_TYPES.has(file.type.toLowerCase())
}

/** Adds `incoming` to `current`, returning what was kept and why anything wasn't. */
export function addAttachments(current: File[], incoming: File[]): { files: File[]; errors: string[] } {
  const files = [...current]
  const errors: string[] = []
  let total = files.reduce((sum, f) => sum + f.size, 0)

  for (const file of incoming) {
    if (isArchive(file)) {
      errors.push(`"${file.name}" is a zip/archive — these can't be attached for security reasons`)
    } else if (file.size === 0) {
      errors.push(`"${file.name}" is empty`)
    } else if (files.some(f => f.name === file.name && f.size === file.size)) {
      continue // picked twice
    } else if (files.length >= MAX_ATTACHMENTS) {
      errors.push(`You can attach at most ${MAX_ATTACHMENTS} files`)
      break
    } else if (total + file.size > MAX_ATTACHMENT_BYTES) {
      errors.push(`"${file.name}" would take attachments over ${MAX_ATTACHMENT_BYTES / (1024 * 1024)} MB`)
    } else {
      files.push(file)
      total += file.size
    }
  }
  return { files, errors }
}

export function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${Math.round(bytes / 1024)} KB`
  return `${(bytes / (1024 * 1024)).toFixed(1)} MB`
}
