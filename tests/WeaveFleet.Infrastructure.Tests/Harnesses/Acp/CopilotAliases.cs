// The Copilot tests were written when Fleet's ACP code was Copilot's alone, and prove that splitting it into a base
// (Harnesses/Acp) and a Copilot layer changed nothing: they run as they were, on the Copilot layer. A test of the base
// names it in full (Base = WeaveFleet.Infrastructure.Harnesses.Acp.AcpHarnessSession).
global using AcpChildSession = WeaveFleet.Infrastructure.Harnesses.Copilot.CopilotChildSession;
global using AcpHarnessSession = WeaveFleet.Infrastructure.Harnesses.Copilot.CopilotHarnessSession;
global using AcpMapper = WeaveFleet.Infrastructure.Harnesses.Copilot.CopilotMapper;
