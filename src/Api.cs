namespace CuProf
{
    /// <summary>Public entry points for scripts and other mods (main thread).</summary>
    public static class Api
    {
        /// <summary>Runs a console sub-command, e.g. Execute("top 20") or Execute("dump 30"), and returns the text output.</summary>
        public static string Execute(string command) => UI.ConsoleCommands.Execute(command);

        /// <summary>Exports the last <paramref name="seconds"/> seconds; returns the session folder.</summary>
        public static string Dump(double seconds, string reason = "api") => Exporter.Dump(seconds, reason);

        /// <summary>Times "Type:Method[;Type:Method]" from now on (all overloads, plus MoveNext for iterators); returns a report.</summary>
        public static string Time(string targets) => UI.ConsoleCommands.Execute("time " + targets);

        public static string StartRecording() => Exporter.StartRecording();
        public static string StopRecording() => Exporter.StopRecording("api");
        public static bool IsRecording => Exporter.Recording;

        /// <summary>Adds a custom marker to events.jsonl (e.g. "boss fight started").</summary>
        public static void Mark(string label) => Exporter.Event("mark", "\"label\":" + Json.Str(label));
    }
}
