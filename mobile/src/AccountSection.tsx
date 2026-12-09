import * as Clipboard from 'expo-clipboard';
import { useState } from 'react';
import { Linking, Pressable, Text, View } from 'react-native';
import { audienceReportStatus, lookupAccount, startAudienceReport, type AudienceReportStatus, type Report } from './api';
import { downloadAndShareCsv } from './csv';
import { Button, ErrorText, Hint, Input, RatingBadge, Section, percent, styles, usePolling } from './ui';

export function AccountSection() {
  const [username, setUsername] = useState('');
  const [report, setReport] = useState<Report | null>(null);
  const [progress, setProgress] = useState<AudienceReportStatus | null>(null);
  const [busy, setBusy] = useState<'lookup' | 'audience' | 'csv' | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [copied, setCopied] = useState(false);

  const run = async (kind: typeof busy, action: () => Promise<void>) => {
    setBusy(kind);
    setError(null);
    try {
      await action();
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setBusy(null);
    }
  };

  const lookup = () =>
    run('lookup', async () => {
      setReport(null);
      setProgress(null);
      setCopied(false);
      setReport(await lookupAccount(username));
    });

  const requestAudience = () =>
    run('audience', async () => {
      if (!report) return;
      const status = await startAudienceReport(report.username);
      if (status.status === 'complete' && status.report) setReport(status.report);
      else setProgress(status);
    });

  // While the audience report is "updating", poll until it's complete.
  usePolling(progress?.status === 'updating', 3000, async () => {
    if (!report) return true;
    const status = await audienceReportStatus(report.username);
    if (status.status === 'complete' && status.report) {
      setReport(status.report);
      setProgress(null);
      return true;
    }
    setProgress(status);
    return false;
  });

  const copyLink = async () => {
    if (!report) return;
    await Clipboard.setStringAsync(report.url);
    setCopied(true);
  };

  return (
    <Section title="Look up an account">
      <View style={styles.row}>
        <Input style={styles.grow} placeholder="@username" value={username} onChangeText={setUsername}
          onSubmitEditing={lookup} returnKeyType="search" />
        <Button title="Go" onPress={lookup} disabled={!username.trim()} busy={busy === 'lookup'} />
      </View>
      <ErrorText message={error} />

      {report && (
        <View style={{ gap: 6 }}>
          <Text style={{ fontWeight: '600' }}>@{report.username}</Text>
          {report.account && (
            <>
              <RatingBadge label="Account" rating={report.account.rating} />
              <Hint>
                {report.account.score != null ? `score ${report.account.score.toFixed(2)}` : 'no score yet'}
                {report.account.confidence === 'low' ? ' · low confidence' : ''}
              </Hint>
              {report.account.reasons.map((r) => (
                <Text key={r} style={{ fontSize: 13 }}>• {r}</Text>
              ))}
            </>
          )}

          {report.audience?.botShare != null ? (
            <>
              <RatingBadge label="Audience" rating={report.audience.rating} />
              <Hint>{percent(report.audience.botShare)} of sampled commenters look like bots ({report.audience.videosScored} videos)</Hint>
            </>
          ) : (
            <Hint>Audience: not scored yet</Hint>
          )}

          {progress ? (
            <Hint>
              Building audience report… {progress.videosComplete}/{progress.videosTotal} videos done
              {progress.pendingCommenters > 0 ? `, ${progress.pendingCommenters} commenters pending` : ''}
            </Hint>
          ) : (
            report.canRequestAudienceReport && (
              <Button title="Get audience report" onPress={requestAudience} busy={busy === 'audience'} />
            )
          )}

          <View style={styles.row}>
            <View style={styles.grow}><Button title={copied ? 'Copied!' : 'Copy link'} onPress={copyLink} /></View>
            <View style={styles.grow}>
              <Button title="Download CSV" busy={busy === 'csv'} onPress={() => run('csv', () => downloadAndShareCsv(report))} />
            </View>
          </View>

          {report.videos.length === 0 ? (
            <Hint>No videos scored yet.</Hint>
          ) : (
            <View>
              <View style={[styles.row, { borderBottomWidth: 1, borderColor: '#d0d7de', paddingBottom: 4 }]}>
                <Text style={[styles.grow, { fontWeight: '600' }]}>Video</Text>
                <Text style={{ width: 86, fontWeight: '600' }}>Uploaded</Text>
                <Text style={{ width: 110, fontWeight: '600' }}>Rating</Text>
              </View>
              {report.videos.map((v) => (
                <Pressable key={v.videoId} onPress={() => Linking.openURL(v.link)} style={[styles.row, { paddingVertical: 4 }]}>
                  <Text style={[styles.grow, { color: '#0969da' }]} numberOfLines={1}>…{v.videoId.slice(-8)}</Text>
                  <Text style={{ width: 86 }}>{v.uploadedAt?.slice(0, 10) ?? '–'}</Text>
                  <Text style={{ width: 110 }}>
                    <RatingBadge rating={v.rating} /> {percent(v.botShare)}
                  </Text>
                </Pressable>
              ))}
            </View>
          )}
        </View>
      )}
    </Section>
  );
}

