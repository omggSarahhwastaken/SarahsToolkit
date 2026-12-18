using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SarahsToolkit.Models;

namespace SarahsToolkit.Services
{
    public class PresetService
    {
        public List<PresetDefinition> LoadPresets()
        {
            var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var json = EmbeddedData.Read("presets.json");
            return JsonSerializer.Deserialize<List<PresetDefinition>>(json, opts)
                ?? new List<PresetDefinition>();
        }

        public PresetImpact Evaluate(PresetDefinition preset,
            List<TweakDefinition> tweaks, TweakService tweakService)
        {
            var impact = new PresetImpact();
            foreach (string id in preset.Tweaks ?? Enumerable.Empty<string>())
            {
                var tw = tweaks.FirstOrDefault(t => t.Id == id);
                if (tw == null) continue;
                impact.Total++;
                TweakState state = tweakService.GetState(tw);
                if (state == TweakState.Unknown) continue;
                impact.Measurable++;
                if (state == TweakState.NotApplied) impact.Pending++;
            }
            foreach (string id in ResolveRevertIds(preset, tweaks))
            {
                var tw = tweaks.FirstOrDefault(t => t.Id == id);
                if (tw == null) continue;
                impact.Total++;
                TweakState state = tweakService.GetState(tw);
                if (state == TweakState.Unknown) continue;
                impact.Measurable++;
                if (state == TweakState.Applied) impact.Pending++;
            }
            return impact;
        }

        public static IEnumerable<string> ResolveRevertIds(PresetDefinition preset,
            List<TweakDefinition> tweaks)
        {
            if (preset.RevertAll)
                return tweaks.Select(t => t.Id);
            return preset.Revert ?? Enumerable.Empty<string>();
        }
    }
}
