import { StatusBar } from 'expo-status-bar';
import { useCallback, useState } from 'react';
import { KeyboardAvoidingView, Linking, Platform, ScrollView, Text } from 'react-native';
import { SafeAreaProvider, SafeAreaView } from 'react-native-safe-area-context';
import { AccountSection } from './src/AccountSection';
import { API_URL } from './src/api';
import { ExportSection } from './src/ExportSection';
import { useNotificationTarget } from './src/notifications';
import { Splash } from './src/Splash';
import { VideoSection } from './src/VideoSection';

export default function App() {
  // A tapped "report is ready" notification (also the one that launched the app) opens that result.
  const opened = useNotificationTarget();
  const [splash, setSplash] = useState(true);
  const hideSplash = useCallback(() => setSplash(false), []);
  return (
    <SafeAreaProvider>
    <SafeAreaView style={{ flex: 1, backgroundColor: '#f6f8fa' }}>
      <StatusBar style={splash ? 'light' : 'dark'} />
      <KeyboardAvoidingView style={{ flex: 1 }} behavior={Platform.OS === 'ios' ? 'padding' : undefined}>
        <ScrollView contentContainerStyle={{ padding: 16 }} keyboardShouldPersistTaps="handled">
          <Text style={{ fontSize: 26, fontWeight: '700', marginBottom: 4 }}>Bot Report</Text>
          <Text style={{ color: '#57606a', marginBottom: 16 }}>
            Ratings are estimates from public activity, not proof. API: {API_URL || 'not set'}
          </Text>
          <AccountSection open={opened?.type === 'audience' ? opened : null} />
          <VideoSection open={opened?.type === 'video' ? opened : null} />
          <ExportSection />
          <Text style={{ color: '#0969da', textAlign: 'center', marginTop: 8, marginBottom: 24 }}
            accessibilityRole="link" onPress={() => Linking.openURL(`${API_URL}/privacy`)}>
            Privacy policy
          </Text>
        </ScrollView>
      </KeyboardAvoidingView>
    </SafeAreaView>
    {splash && <Splash onDone={hideSplash} />}
    </SafeAreaProvider>
  );
}
