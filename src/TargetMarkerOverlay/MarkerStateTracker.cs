using System;
using System.Collections.Generic;
using System.Globalization;

namespace TargetMarkerOverlay
{
    public sealed class MarkerStateTracker
    {
        private readonly object sync = new object();
        private readonly Dictionary<int, MarkerAssignment> byMarker = new Dictionary<int, MarkerAssignment>();
        // The two indexes share assignments and are only read or changed under sync.
        private readonly Dictionary<uint, MarkerAssignment> byTarget = new Dictionary<uint, MarkerAssignment>();
        private readonly Dictionary<uint, CombatantInfo> combatants = new Dictionary<uint, CombatantInfo>();
        public string Language { get; set; } = Localization.English;
        public event EventHandler StateChanged;
        public event EventHandler<string> Activity;

        public void ProcessLine(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            try
            {
                if (raw.IndexOf('|') >= 0) ProcessNetwork(raw);
                else ProcessParsed(raw.Trim());
            }
            catch (Exception ex)
            {
                Activity?.Invoke(this, Localization.Get(Language, "ParseError", ex.Message));
            }
        }

        private void ProcessNetwork(string raw)
        {
            // Most network lines are unrelated. Reject them before allocating any fields.
            int start = 0;
            while (start < raw.Length && char.IsWhiteSpace(raw[start])) start++;
            if (raw.Length - start < 3) return;
            if (raw[start] == '2' && raw[start + 1] == '5' && raw.Length - start >= 4 &&
                raw[start + 2] == '0' && raw[start + 3] == '|')
            {
                Clear(Localization.Get(Language, "ProcessCleared"));
                return;
            }
            if (raw[start + 2] != '|') return;
            var kind = raw[start + 1];
            bool marker = raw[start] == '2' && kind == '9';
            if (!marker)
            {
                if (raw[start] != '0') return;
                if (kind == '1') { Clear(Localization.Get(Language, "ZoneCleared")); return; }
                if (kind == '2') { Clear(Localization.Get(Language, "PlayerCleared")); return; }
                if (kind != '3' && kind != '4') return;
            }
            var timestampEnd = raw.IndexOf('|', start + 3);
            if (timestampEnd < 0) return;
            var fields = new Fields(raw, timestampEnd + 1, '|');
            if (marker) ReadMarker(fields);
            else if (kind == '3') ReadCombatant(fields, true);
            else RemoveCombatant(ParseHex(fields.Read()));
        }

        private void ProcessParsed(string raw)
        {
            var sign = raw.IndexOf("SignMarker 1D:", StringComparison.OrdinalIgnoreCase);
            if (sign >= 0)
            {
                ReadMarker(new Fields(raw, sign + "SignMarker 1D:".Length, ':'));
                return;
            }

            var add = raw.IndexOf("AddCombatant 03:", StringComparison.OrdinalIgnoreCase);
            if (add >= 0)
            {
                ReadCombatant(new Fields(raw, add + "AddCombatant 03:".Length, ':'), false);
                return;
            }

            var remove = raw.IndexOf("RemoveCombatant 04:", StringComparison.OrdinalIgnoreCase);
            if (remove >= 0)
            {
                var fields = new Fields(raw, remove + "RemoveCombatant 04:".Length, ':');
                RemoveCombatant(ParseHex(fields.Read()));
                return;
            }

            if (raw.IndexOf("Territory 01:", StringComparison.OrdinalIgnoreCase) >= 0) Clear(Localization.Get(Language, "ZoneCleared"));
            else if (raw.IndexOf("ChangePrimaryPlayer 02:", StringComparison.OrdinalIgnoreCase) >= 0) Clear(Localization.Get(Language, "PlayerCleared"));
            else if (raw.IndexOf("Process ", StringComparison.OrdinalIgnoreCase) >= 0) Clear(Localization.Get(Language, "ProcessCleared"));
        }

        // Read only the required prefix. Large combatant tails and marker source fields
        // never need to become strings. A missing field differs from a present empty one.
        private struct Fields
        {
            private readonly string line;
            private readonly char separator;
            private int next;

            public Fields(string line, int next, char separator)
            {
                this.line = line;
                this.next = next;
                this.separator = separator;
            }

            public bool HasNext => next >= 0;

            public void Skip()
            {
                if (!HasNext) return;
                var end = line.IndexOf(separator, next);
                next = end < 0 ? -1 : end + 1;
            }

            public string Read()
            {
                if (!HasNext) return null;
                var start = next;
                Skip();
                return HasNext ? line.Substring(start, next - start - 1) : line.Substring(start).TrimEnd();
            }
        }

        private void ReadCombatant(Fields fields, bool network)
        {
            var id = ParseHex(fields.Read());
            var name = fields.Read();
            var job = fields.Read();
            if (job != null && (!network || fields.HasNext)) UpsertCombatant(id, name, ParseHexInt(job));
        }

        private void ReadMarker(Fields fields)
        {
            var operation = fields.Read();
            var marker = fields.Read();
            fields.Skip();
            fields.Skip();
            var target = fields.Read();
            if (!fields.HasNext) return;
            uint targetId = 0;
            if (!string.IsNullOrWhiteSpace(target) &&
                !uint.TryParse(target, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out targetId)) return;
            int code;
            if (!int.TryParse(marker, NumberStyles.Integer, CultureInfo.InvariantCulture, out code))
            {
                // An empty code on a target-only delete is not Attack 1 (code zero).
                if (string.IsNullOrWhiteSpace(marker) && operation.Equals("Delete", StringComparison.OrdinalIgnoreCase) &&
                    targetId != 0 && targetId != 0xE0000000) RemoveTarget(targetId, false);
                return;
            }
            ApplyMarker(operation, code, targetId, fields.Read());
        }

        private bool RemoveAssignment(int code)
        {
            MarkerAssignment old;
            if (!byMarker.TryGetValue(code, out old)) return false;
            byTarget.Remove(old.TargetId);
            return byMarker.Remove(code);
        }

        private void ApplyMarker(string operation, int markerCode, uint targetId, string targetName)
        {
            var changed = false;
            lock (sync)
            {
                if (operation.Equals("Delete", StringComparison.OrdinalIgnoreCase))
                {
                    // A late deletion must not remove a marker that has already moved.
                    MarkerAssignment current;
                    if (byMarker.TryGetValue(markerCode, out current) &&
                        (targetId == 0 || targetId == 0xE0000000 || current.TargetId == targetId))
                        changed = RemoveAssignment(markerCode);
                }
                else if (operation.Equals("Add", StringComparison.OrdinalIgnoreCase) || operation.Equals("Update", StringComparison.OrdinalIgnoreCase))
                {
                    CombatantInfo combatant;
                    combatants.TryGetValue(targetId, out combatant);
                    var name = string.IsNullOrWhiteSpace(targetName) ? (combatant?.Name ?? "Unknown") : targetName;
                    var job = combatant?.JobId ?? 0;
                    MarkerAssignment previous;
                    if (byTarget.TryGetValue(targetId, out previous) && previous.MarkerCode != markerCode)
                        RemoveAssignment(previous.MarkerCode);
                    MarkerAssignment current;
                    if (byMarker.TryGetValue(markerCode, out current))
                    {
                        current.UpdatedAt = DateTime.UtcNow;
                        if (current.TargetId == targetId && current.TargetName == name && current.JobId == job) return;
                        byTarget.Remove(current.TargetId);
                    }
                    else
                    {
                        current = new MarkerAssignment { MarkerCode = markerCode, UpdatedAt = DateTime.UtcNow };
                        byMarker.Add(markerCode, current);
                    }
                    current.TargetId = targetId;
                    current.TargetName = name;
                    current.JobId = job;
                    byTarget[targetId] = current;
                    changed = true;
                }
            }
            if (changed)
            {
                Activity?.Invoke(this, operation + " / " + MarkerCatalog.Get(markerCode).Label + " / " + (targetName ?? ""));
                StateChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private void UpsertCombatant(uint id, string name, int jobId)
        {
            if (id == 0) return;
            var changed = false;
            lock (sync)
            {
                CombatantInfo info;
                if (!combatants.TryGetValue(id, out info))
                {
                    info = new CombatantInfo { Id = id };
                    combatants.Add(id, info);
                }
                info.Name = name;
                info.JobId = jobId;
                MarkerAssignment marker;
                if (!byTarget.TryGetValue(id, out marker)) return;
                var newName = string.IsNullOrWhiteSpace(name) ? marker.TargetName : name;
                changed = marker.JobId != jobId || marker.TargetName != newName;
                marker.JobId = jobId;
                marker.TargetName = newName;
            }
            if (changed) StateChanged?.Invoke(this, EventArgs.Empty);
        }

        private void RemoveCombatant(uint id) => RemoveTarget(id, true);

        private void RemoveTarget(uint id, bool removeCombatant)
        {
            var changed = false;
            lock (sync)
            {
                if (removeCombatant) combatants.Remove(id);
                MarkerAssignment marker;
                if (byTarget.TryGetValue(id, out marker)) changed = RemoveAssignment(marker.MarkerCode);
            }
            if (changed) StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Clear(string reason = null)
        {
            var changed = false;
            lock (sync)
            {
                changed = byMarker.Count > 0;
                byMarker.Clear();
                byTarget.Clear();
                combatants.Clear();
            }
            Activity?.Invoke(this, reason ?? Localization.Get(Language, "StateCleared"));
            if (changed) StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public List<MarkerAssignment> Snapshot()
        {
            lock (sync)
            {
                var snapshot = new List<MarkerAssignment>(byMarker.Count);
                foreach (var x in byMarker.Values) snapshot.Add(new MarkerAssignment
                {
                    MarkerCode = x.MarkerCode, TargetId = x.TargetId, TargetName = x.TargetName,
                    JobId = x.JobId, UpdatedAt = x.UpdatedAt,
                });
                return snapshot;
            }
        }

        private static uint ParseHex(string value)
        {
            uint result;
            return uint.TryParse((value ?? "").Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out result) ? result : 0;
        }

        private static int ParseHexInt(string value)
        {
            int result;
            return int.TryParse((value ?? "").Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out result) ? result : 0;
        }

    }
}
