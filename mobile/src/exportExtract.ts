/**
 * Extracts the few fields we need from a TikTok data export, ON THE PHONE (docs/02).
 * Only this small payload is uploaded: never DMs, address, phone, birth date, device ids, etc.
 *
 * Observed export shape (2026-12):
 *   "Profile And Settings" → "Profile Info" → "ProfileMap" → { userName, followerCount, followingCount, … }
 *   "Comment" → "Comments" → "CommentsList" → [{ date: "YYYY-MM-DD HH:MM:SS UTC", comment, originalPostUrl, … }]
 *   "Post" → "Posts" → "VideoList" → [...] or null
 * Keys are matched case-insensitively and a few older names are accepted, since the format isn't documented.
 */

export interface ExportPayload {
  userName: string;
  followerCount: number | null;
  followingCount: number | null;
  postsCount: number | null;
  comments: { date: string | null; text: string; videoId: string | null }[];
}

type Json = unknown;

/** First matching key (case-insensitive) among the candidates. */
function pick(obj: Json, ...names: string[]): Json {
  if (!obj || typeof obj !== 'object' || Array.isArray(obj)) return undefined;
  const entries = Object.entries(obj as Record<string, Json>);
  for (const name of names) {
    const hit = entries.find(([k]) => k.toLowerCase() === name.toLowerCase());
    if (hit) return hit[1];
  }
  return undefined;
}

const path = (obj: Json, ...steps: string[][]) => steps.reduce<Json>((o, names) => pick(o, ...names), obj);

const toNumber = (v: Json): number | null => {
  const n = typeof v === 'number' ? v : typeof v === 'string' ? Number(v.replace(/,/g, '')) : NaN;
  return Number.isFinite(n) ? n : null;
};

const toText = (v: Json): string | null => (typeof v === 'string' && v.trim() && v.trim() !== 'N/A' ? v.trim() : null);

export class ExportFormatError extends Error {}

export function extractExport(raw: string): ExportPayload {
  let root: Json;
  try {
    root = JSON.parse(raw);
  } catch {
    throw new ExportFormatError("That file isn't valid JSON. Make sure you requested your TikTok data in JSON format.");
  }

  const profile = path(root,
    ['Profile And Settings', 'Profile'],
    ['Profile Info', 'Profile Information'],
    ['ProfileMap']);
  const userName = toText(pick(profile, 'userName', 'username'));
  if (!userName) {
    throw new ExportFormatError(
      "Couldn't find your username in the export. When requesting your data, include \"Profile and settings\".");
  }

  const list = path(root, ['Comment', 'Comments'], ['Comments'], ['CommentsList']);
  const comments = (Array.isArray(list) ? list : [])
    .map((c) => {
      const text = toText(pick(c, 'comment', 'Comment'));
      const url = toText(pick(c, 'originalPostUrl', 'original post link')) ?? '';
      return {
        date: toText(pick(c, 'date', 'Date')),
        text: text ?? '',
        videoId: /\/(?:video|photo)\/(\d{8,25})/.exec(url)?.[1] ?? null,
      };
    })
    .filter((c) => c.text.length > 0);

  const videos = path(root, ['Post', 'Video'], ['Posts', 'Videos'], ['VideoList']);
  const postsCount = Array.isArray(videos) ? videos.length : videos === null ? 0 : null;

  return {
    userName,
    followerCount: toNumber(pick(profile, 'followerCount')),
    followingCount: toNumber(pick(profile, 'followingCount')),
    postsCount,
    comments,
  };
}
