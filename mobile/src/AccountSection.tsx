import * as Clipboard from 'expo-clipboard';
import { useEffect, useState } from 'react';
import { Text, View } from 'react-native';
import { audienceReportStatus, lookupAccount, startAudienceReport, type AudienceReportStatus, type Report } from './api';
import { downloadCsv, shareCsv } from './csv';
import { getPushToken, useOnScreen } from './notifications';
import { Button, ErrorText, Hint, Input, Progress, RatingBadge, Reasons, Section, percent, styles, usePolling } from './ui';

/** `open`: a tapped "audience report is ready" notification; shows that account's report. */
export function AccountSection({ open }: { open?: { username: string; key: string } | null }) {
  const [username, setUsername] = useState('');
  const [report, setReport] = useState<Report | null>(null);
  const [analyzing, setAnalyzing] = useState(false);
  const [progress, setProgress] = useState<AudienceReportStatus | null>(null);
  const [busy, setBusy] = useState<'lookup' | 'audience' | 'csv' | null>(null);
  const [error, setError] = useState<string | null>(null);
  // The progress bar shows this report: a notification for it needs no banner.
  useOnScreen(report && analyzing ? { type: 'audience', username: report.username } : null);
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

  const lookup = (name = username) =>
    run('lookup', async () => {
      setReport(null);
      setAnalyzing(false);
      setProgress(null);
      setCopied(false);
      const found = await lookupAccount(name);
      setReport(found);
      // A report started earlier keeps running on the server even if the app was closed: pick it back up.
      if (found.audienceReportInProgress) setAnalyzing(true);
    });

  // Opened from a notification: look the account up, which shows its finished audience report.
  // A notification tap is an outside event this effect syncs to, run once per tap (keyed), so the
  // state updates here are intended.
  useEffect(() => {
    if (!open) return;
    // eslint-disable-next-line react-hooks/set-state-in-effect
    setUsername(open.username);
    lookup(open.username);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open?.key]);

  const requestAudience = () =>
    run('audience', async () => {
      if (!report) return;
      // First time: asks permission to notify when the report is ready (it keeps running if the app is closed).
      const pushToken = await getPushToken();
      const status = await startAudienceReport(report.username, pushToken);
      if (status.status === 'complete' && status.report) setReport(status.report);
      else {
        setProgress(status);
        setAnalyzing(true);
      }
    });

  // While the audience is being analyzed, poll quietly until the report is ready.
  usePolling(analyzing, 3000, async () => {
    if (!report) return true;
    const status = await audienceReportStatus(report.username);
    setProgress(status);
    if (status.status === 'complete' && status.report) {
      setReport(status.report);
      setAnalyzing(false);
      setCopied(false);
      return true;
    }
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
          onSubmitEditing={() => lookup()} returnKeyType="search" />
        <Button title="Go" onPress={() => lookup()} disabled={!username.trim()} busy={busy === 'lookup'} />
      </View>
      <ErrorText message={error} />

      {report && (
        <View style={{ gap: 6 }}>
          <Text style={{ fontWeight: '600' }}>@{report.username}</Text>
          {report.account && (
            <>
              <RatingBadge label="Account" rating={report.account.rating} />
              <Hint>
                {report.account.confidence === 'low'
                  ? 'Low confidence: some information is missing, so this rating may change.'
                  : 'High confidence'}
              </Hint>
              <Reasons reasons={report.account.reasons} />
            </>
          )}

          {analyzing ? (
            <Progress label="Analyzing audience"
              checked={progress?.commentersChecked ?? 0} total={progress?.commentersTotal ?? 0} />
          ) : report.audience?.botShare != null ? (
            <>
              <RatingBadge label="Audience" rating={report.audience.rating} />
              <Hint>{percent(report.audience.botShare)} suspected bots</Hint>
            </>
          ) : (
            <>
              {report.audienceShortfall && <Hint>Not enough comments to rate this audience</Hint>}
              {report.canRequestAudienceReport && (
                <Button title={report.audienceShortfall ? 'Check again' : 'Get audience report'}
                  onPress={requestAudience} busy={busy === 'audience'} />
              )}
            </>
          )}

          <View style={styles.row}>
            <View style={styles.grow}><Button title={copied ? 'Copied!' : 'Copy link'} onPress={copyLink} /></View>
            <View style={styles.grow}>
              <Button title="Download CSV" onPress={() => run('csv', () => downloadCsv(report))} />
            </View>
          </View>
          <Text style={styles.link} onPress={() => run('csv', () => shareCsv(report))}>Share CSV file…</Text>
        </View>
      )}
    </Section>
  );
}
