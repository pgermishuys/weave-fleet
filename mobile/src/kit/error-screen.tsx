// What a screen shows when drawing it threw: what happened, in a line, and two ways on (draw it again, or go back to
// Projects) instead of a blank screen that only a restart clears.
import { View } from "react-native";
import { Button } from "./controls";
import { Icon } from "./icons";
import { Text } from "./text";
import { errorSummary } from "./error-screen-core";
import { useTheme } from "~/theme";

export function ErrorScreen({ error, onTryAgain, onHome }: { error: unknown; onTryAgain: () => void; onHome: () => void }) {
  const { color } = useTheme();
  return (
    <View testID="error-screen" style={{ flex: 1, backgroundColor: color.panel, alignItems: "center", justifyContent: "center", paddingHorizontal: 32, gap: 10 }}>
      <Icon name="alert" size={28} color={color.error} />
      <Text size={18} weight="semibold" style={{ textAlign: "center" }}>This screen couldn't be shown</Text>
      <Text size={14} tone="muted" style={{ textAlign: "center" }}>{errorSummary(error)}</Text>
      <View style={{ gap: 8, marginTop: 10, alignSelf: "stretch" }}>
        <Button testID="error-try-again" label="Try again" icon="reload" variant="primary" onPress={onTryAgain} />
        <Button testID="error-home" label="Go to Projects" onPress={onHome} />
      </View>
    </View>
  );
}
