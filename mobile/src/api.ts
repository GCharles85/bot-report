import { fetch } from 'expo/fetch';
import { File, FileMode } from 'expo-file-system';
import { readMp4DurationSeconds } from './mp4Duration';
import type { ExportPayload } from './exportExtract';

/** Set in .env (EXPO_PUBLIC_API_URL=http://<your PC's LAN IP>:5080) — see README. */
export const API_URL = (process.env.EXPO_PUBLIC_API_URL ?? '').replace(/\/+$/, '');

export type Rating = 'green' | 'yellow' | 'red' | 'unknown';

export interface AccountScore {
  rating: Rating;
  score: number | null;
  confidence: 'high' | 'low';
  factors: Record<string, number | null>;
  reasons: string[];
}

export interface AudienceScore {
  rating: Rating;
  botShare: number | null;
  videosScored: number;
}

export interface ReportVideoRow {
  videoId: string;
  link: string;
  uploadedAt: string | null;
  scoredAt: string;
  rating: Rating;
  botShare: number | null;
  commentCount: number;
  commentersScored: number;
}

export interface Report {
  id: string;
  url: string;
  csvUrl: string;
  createdAt: string;
  username: string;
  account: AccountScore | null;
  audience: AudienceScore | null;
  videos: ReportVideoRow[];
  canRequestAudienceReport: boolean;
  /** Started earlier (maybe before the app was closed) and still running: show its progress. */
  audienceReportInProgress: boolean;
  /** The last audience report finished without a rating: too few videos had enough comments. */
  audienceShortfall: AudienceShortfall | null;
}

export interface AudienceShortfall {
  videosChecked: number;
  videosRated: number;
  videosNeeded: number;
}

export interface AudienceReportStatus {
  status: 'complete' | 'updating';
  videosTotal: number;
  videosComplete: number;
  pendingCommenters: number;
  commentersTotal: number;
  commentersChecked: number;
  report: Report | null;
}

export interface VideoResult {
  videoId: string;
  owner: string;
  link: string;
  status: 'complete' | 'updating';
  pendingCommenters: number;
  commentersTotal: number;
  commentersChecked: number;
  rating: Rating;
  botShare: number | null;
  commentersScored: number;
  matchedBy: string | null;
}

export interface ExportResult {
  username: string;
  commentsReceived: number;
  commentsStored: number;
  account: AccountScore | null;
}

/** Error from the API: a message for the user, a machine-readable reason, and backup options. */
export class ApiError extends Error {
  constructor(message: string, public reason: string, public options: string[] = [], public status = 0) {
    super(message);
  }
}

/**
 * A random id for this run of the app, sent with every request. The server's per-client rate limits
 * use it, so phones sharing one IP address (common on mobile networks) each get their own allowance.
 * Not stored and not tied to the user: it's new every time the app starts.
 */
const CLIENT_ID = `${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 12)}`;

async function call<T>(path: string, init?: Parameters<typeof fetch>[1]): Promise<{ status: number; body: T }> {
  if (!API_URL) throw new ApiError('EXPO_PUBLIC_API_URL is not set. See the README.', 'noApiUrl');
  let response: Awaited<ReturnType<typeof fetch>>;
  try {
    const headers = { ...(init?.headers as Record<string, string> | undefined), 'X-Client-Id': CLIENT_ID };
    response = await fetch(`${API_URL}${path}`, { ...init, headers });
  } catch {
    throw new ApiError(
      __DEV__
        ? `Can't reach the API at ${API_URL}. Is it running, and is the phone on the same Wi-Fi?`
        : "Can't reach Bot Report. Check your internet connection and try again.",
      'network',
    );
  }
  const text = await response.text();
  const body = text ? JSON.parse(text) : null;
  if (!response.ok && response.status !== 202) {
    throw new ApiError(body?.error ?? `Request failed (${response.status}).`, body?.reason ?? 'error', body?.options ?? [], response.status);
  }
  return { status: response.status, body: body as T };
}

const json = (body: unknown) => ({
  method: 'POST',
  headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify(body),
});

export const lookupAccount = async (username: string) =>
  (await call<Report>('/api/accounts/lookup', json({ username }))).body;

/** `pushToken`: notify this phone when the report is ready, even if the app is closed by then. */
export const startAudienceReport = async (username: string, pushToken?: string | null) =>
  (await call<AudienceReportStatus>(
    `/api/accounts/${encodeURIComponent(username)}/audience-report`,
    pushToken ? json({ pushToken }) : { method: 'POST' },
  )).body;

export const audienceReportStatus = async (username: string) =>
  (await call<AudienceReportStatus>(`/api/accounts/${encodeURIComponent(username)}/audience-report`)).body;

export async function lookupVideoByLink(link: string, pushToken?: string | null): Promise<VideoResult> {
  const form = new FormData();
  form.append('link', link);
  if (pushToken) form.append('pushToken', pushToken);
  return (await call<VideoResult>('/api/videos/lookup', { method: 'POST', body: form })).body;
}

export async function lookupVideoByFile(
  file: { uri: string; name: string },
  username: string,
  comments: string[],
  pushToken?: string | null,
): Promise<VideoResult> {
  // The video never leaves the phone: we send its name (which often contains the video id) and its
  // length (read from the file's header), which the server uses to narrow down the candidates.
  const durationSeconds = await videoDurationSeconds(file.uri);
  const form = new FormData();
  form.append('fileName', file.name);
  if (durationSeconds != null) form.append('durationSeconds', durationSeconds.toFixed(3));
  form.append('username', username);
  if (pushToken) form.append('pushToken', pushToken);
  for (const c of comments) if (c.trim()) form.append('comments', c.trim());
  return (await call<VideoResult>('/api/videos/lookup', { method: 'POST', body: form })).body;
}

/** Reads the length from the MP4/MOV header via random access: only a few small reads, not the whole file. */
async function videoDurationSeconds(uri: string): Promise<number | null> {
  let handle: ReturnType<File['open']> | null = null;
  try {
    handle = new File(uri).open(FileMode.ReadOnly);
    const h = handle;
    return await readMp4DurationSeconds({
      size: h.size ?? 0,
      read: async (offset, length) => {
        h.offset = offset;
        return h.readBytes(length);
      },
    });
  } catch {
    return null; // not fatal: the server can still match by file name or pasted comments
  } finally {
    handle?.close();
  }
}

export const videoStatus = async (videoId: string) =>
  (await call<VideoResult>(`/api/videos/${videoId}`)).body;

export const uploadExport = async (payload: ExportPayload) =>
  (await call<ExportResult>('/api/exports/tiktok', json(payload))).body;
