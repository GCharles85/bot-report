import { File, Paths } from 'expo-file-system';
import * as Sharing from 'expo-sharing';
import type { Report } from './api';

/** Downloads the report's CSV into the app's cache, then opens the share sheet (Save to Files, email, …). */
export async function downloadAndShareCsv(report: Report): Promise<void> {
  const target = new File(Paths.cache, `bot-report-${report.username}-${report.id}.csv`);
  if (target.exists) target.delete();
  const file = await File.downloadFileAsync(report.csvUrl, target);
  if (!(await Sharing.isAvailableAsync())) throw new Error('Sharing is not available on this device.');
  await Sharing.shareAsync(file.uri, {
    mimeType: 'text/csv',
    UTI: 'public.comma-separated-values-text',
    dialogTitle: 'Save or share the CSV',
  });
}
