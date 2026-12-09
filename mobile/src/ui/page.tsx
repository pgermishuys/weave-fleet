// A tab's page: the bar (if any), then the panel, edge to edge, with a large heading.
import type { ReactNode } from "react";
import { View } from "react-native";
import { useSafeAreaInsets } from "react-native-safe-area-context";
import { Panel, Text } from "~/kit";

/** The safe-area top, `bar` (the strip of controls at the top), then the page. */
export function PanelPage({ bar, children }: { bar?: ReactNode; children: ReactNode }) {
  const insets = useSafeAreaInsets();
  return (
    <Panel style={{ flex: 1, paddingTop: insets.top + 4 }}>
      {bar}
      <View style={{ flex: 1 }}>{children}</View>
    </Panel>
  );
}

export function Heading({ title, children }: { title: string; children?: ReactNode }) {
  return (
    <View style={{ paddingHorizontal: 16, paddingTop: 16, paddingBottom: 10, gap: 4 }}>
      <Text size={26} weight="semibold">{title}</Text>
      {children}
    </View>
  );
}
