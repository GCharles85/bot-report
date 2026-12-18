import { File } from 'expo-file-system';
import { useState } from 'react';
import { Text, View } from 'react-native';
import { uploadExport, type ExportResult } from './api';
import { extractExport } from './exportExtract';
import { pickFile } from './pickFile';
import { Button, ErrorText, Hint, RatingBadge, Reasons, Section } from './ui';

export function ExportSection() {
  const [result, setResult] = useState<ExportResult | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const pickAndUpload = async () => {
    setError(null);
    setResult(null);
    const picked = await pickFile(['application/json', 'text/plain', '*/*']);
    if (!picked) return;
    setBusy(true);
    const file = new File(picked.uri);
    try {
      // Read and extract on the phone; only usernames, counts and your comments are sent.
      const payload = extractExport(await file.text());
      setResult(await uploadExport(payload));
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      // On iOS the picker copied the export (with your DMs) into our cache: remove that copy.
      // Never delete otherwise: on Android the URI points at the user's ORIGINAL file.
      if (picked.isOurCopy) {
        try { if (file.exists) file.delete(); } catch { /* best effort */ }
      }
      setBusy(false);
    }
  };

  return (
    <Section title="Rate yourself from your TikTok data">
      <Hint>
        In TikTok: Settings → Account → Download your data → JSON. Pick the user_data_tiktok.json file here.
        It&apos;s read on your phone; only your username, follower/following/post counts and your comments are uploaded.
      </Hint>
      <Button title="Choose export file" onPress={pickAndUpload} busy={busy} />
      <ErrorText message={error} />
      {result && (
        <View style={{ gap: 4 }}>
          <Text style={{ fontWeight: '600' }}>@{result.username}</Text>
          {result.account && <RatingBadge label="You" rating={result.account.rating} />}
          {result.account && (
            <Hint>
              {result.account.confidence === 'low'
                ? 'Low confidence: some information is missing, so this rating may change.'
                : 'High confidence'}
            </Hint>
          )}
          {result.account && <Reasons reasons={result.account.reasons} />}
        </View>
      )}
    </Section>
  );
}
