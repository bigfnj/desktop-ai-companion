using System.Collections.Generic;

namespace DesktopAICompanion
{
    /// <summary>
    /// The app's half of <see cref="CompanionFormatFeatures"/>: what the tick runtime compiled into this build runs.
    /// Only the app compiles this file; Studio and the converter compile the validator without it, so their supported
    /// set stays empty (see the note on the class).
    /// </summary>
    internal static partial class CompanionFormatFeatures
    {
        /// <summary>A token is listed once every class and construct it gates runs here. 'packs' runs: members resolve
        /// each other inside their pack and are staged on demand (TickPacks.cs, TickPackBinding.cs). 'windows' runs its
        /// classes with the per-type window switch OFF until the user turns it on in the Pets pane: until then the
        /// animation plays and no window moves (policy:window-off-plays).</summary>
        static partial void AddRuntimeFeatures(List<string> supported)
        {
            supported.Add(Tick);
            supported.Add(Actions);
            supported.Add(Behaviours);
            supported.Add(Expressions);
            supported.Add(Lifecycle);
            supported.Add(Social);
            supported.Add(Windows);
            supported.Add(Hotspots);
            supported.Add(Variables);
            supported.Add(Packs);
            // 'wav' runs: a WAV clip decodes and plays through the same clip path as an MP3 one (AudioOutput.PlayClip).
            supported.Add(Wav);
            // 'statements' runs: the SafeScript statement grammar and its object model (SafeScript.cs), with script
            // globals per action activation (TickScriptGlobals) and companion references (TickScriptContext).
            supported.Add(Statements);
            // 'pages' runs: Xml.ReadImages stages every page's cells into the one sprite store, in tile order.
            supported.Add(Pages);
            supported.Add(HexLiterals);
        }

        static partial void CheckRuntimeClass(string embeddedClass, ref bool runs)
        {
            runs = Shimeji.TickWorld.RunsEmbeddedClass(embeddedClass);
        }
    }
}
