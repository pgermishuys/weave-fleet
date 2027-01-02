import { useFonts } from "expo-font";
import { router, Stack, type ErrorBoundaryProps } from "expo-router";
import { StatusBar } from "expo-status-bar";
import * as SplashScreen from "expo-splash-screen";
import { useEffect } from "react";
import { SafeAreaProvider } from "react-native-safe-area-context";
import { useForegroundConnections } from "~/fleet/hooks";
import { machines } from "~/fleet/machines";
import { fontAssets } from "~/theme/fonts";
import { ThemeProvider, useTheme } from "~/theme";
import { ErrorScreen } from "~/kit";

void SplashScreen.preventAutoHideAsync().catch(() => {});

function Shell() {
  const { color, scheme } = useTheme();
  useForegroundConnections();
  return (
    <>
      <StatusBar style={scheme === "dark" ? "light" : "dark"} />
      <Stack screenOptions={{ headerShown: false, freezeOnBlur: true, contentStyle: { backgroundColor: color.panel } }} />
    </>
  );
}

/**
 * A screen whose drawing throws shows what happened, with Try again and Go to Projects, instead of a blank screen that
 * needs a restart. It's drawn in place of the whole app, so it brings its own theme. (An error in Android's renderer
 * itself, below the JS, still ends the app: that can't be caught here.)
 */
export function ErrorBoundary({ error, retry }: ErrorBoundaryProps) {
  return (
    <SafeAreaProvider>
      <ThemeProvider>
        <ErrorScreen error={error} onTryAgain={() => void retry()} onHome={() => { router.replace("/"); void retry(); }} />
      </ThemeProvider>
    </SafeAreaProvider>
  );
}

export default function RootLayout() {
  const [fontsReady] = useFonts(fontAssets);
  useEffect(() => void machines.load().catch(() => {}), []);
  useEffect(() => {
    if (fontsReady) void SplashScreen.hideAsync().catch(() => {});
  }, [fontsReady]);
  if (!fontsReady) return null;
  return (
    <SafeAreaProvider>
      <ThemeProvider>
        <Shell />
      </ThemeProvider>
    </SafeAreaProvider>
  );
}
