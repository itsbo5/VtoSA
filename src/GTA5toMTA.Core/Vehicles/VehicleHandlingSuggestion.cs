using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using GTA5toMTA.Core.Mesh;

namespace GTA5toMTA.Core.Vehicles
{
    /// <summary>
    /// A handling.cfg line suggestion for a converted vehicle. Mass, turn mass, drag and centre of mass are estimated
    /// from the converted model's size; every other column comes from the stock SA Huntley (model 579), the default
    /// donor. These are starting values to tune in game, not measured physics.
    /// </summary>
    public sealed class VehicleHandlingSuggestion
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // Stock SA handling.cfg line of the Huntley (579), used for every column not derived from the model.
        public const string DonorName = "HUNTLEY";
        public const int DonorModelId = 579;
        private static readonly string[] DonorColumns =
        {
            "HUNTLEY", "2500.0", "6000.0", "2.5", "0.0", "0.0", "-0.20", "80", "0.62", "0.89", "0.5",
            "5", "160.0", "25.0", "25.0", "4", "P", "7.0", "0.45", "0", "35.0",
            "1.0", "0.05", "0.0", "0.45", "-0.21", "0.45", "0.3", "0.44", "0.35",
            "40000", "20", "4404", "0", "1", "0"
        };

        public float Mass { get; set; }
        public float TurnMass { get; set; }
        public float DragCoeff { get; set; }
        public Vector3 CenterOfMass { get; set; }
        public float CollisionDamageMultiplier { get; set; }
        public float SuspensionUpperLimit { get; set; }
        public float SuspensionLowerLimit { get; set; }
        public string HandlingId { get; set; }
        public string Line { get; set; }

        /// <param name="bounds">Visible body bounds (wheels included).</param>
        public static VehicleHandlingSuggestion Build(string handlingId, BoundingBox3 bounds, float frontAxleY, float rearAxleY, DamageSettings damage)
        {
            var size = bounds.Size;
            float volume = Math.Max(0.1f, size.X * size.Y * size.Z);
            // ~115 kg per m^3 of bounding box gives real-world-like masses for cars and SUVs (a 2.0 x 5.2 x 2.0 m SUV
            // -> ~2.4 t); clamp to the range of SA's automobiles.
            float mass = Clamp((float)Math.Round(volume * 115f / 50f) * 50f, 800f, 5000f);
            // Box inertia about Z, slightly reduced (mass is concentrated low and in the middle), as in stock lines.
            float turnMass = (float)Math.Round(mass * (size.X * size.X + size.Y * size.Y) / 12f * 0.95f / 10f) * 10f;
            // Tall, boxy shapes have more drag: 1.6 (low car) .. 2.5 (SUV / van).
            float ratio = size.Z / Math.Max(0.1f, size.X);
            float drag = (float)Math.Round(1.6f + 0.9f * Clamp((ratio - 0.6f) / 0.4f, 0f, 1f), 1);
            // Centre of mass: between the axles, a little below the model origin (keeps SUVs from rolling too easily).
            float comY = (float)Math.Round((frontAxleY + rearAxleY) * 0.5f, 2);
            float comZ = (float)Math.Round(-0.1f * size.Z, 2);

            var s = new VehicleHandlingSuggestion
            {
                HandlingId = handlingId,
                Mass = mass,
                TurnMass = turnMass,
                DragCoeff = drag,
                CenterOfMass = new Vector3(0f, comY, comZ),
                CollisionDamageMultiplier = damage?.CollisionDamageMultiplier ?? 0.35f,
                SuspensionUpperLimit = 0.45f,
                SuspensionLowerLimit = -0.21f
            };
            var cols = (string[])DonorColumns.Clone();
            cols[0] = handlingId;
            cols[1] = F(mass, "0.0");
            cols[2] = F(turnMass, "0.0");
            cols[3] = F(drag, "0.0");
            cols[4] = "0.0";
            cols[5] = F(comY, "0.0#");
            cols[6] = F(comZ, "0.0#");
            cols[29] = F(s.CollisionDamageMultiplier, "0.0#");
            s.Line = string.Join(" ", cols);
            return s;
        }

        private static string F(float v, string fmt) => v.ToString(fmt, Inv);
        private static float Clamp(float v, float lo, float hi) => v < lo ? lo : v > hi ? hi : v;

        /// <summary>Text file: the line, what was derived, and which values matter for crash damage.</summary>
        public string ToText(int replacedModelId)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# handling.cfg suggestion (GTA SA). Columns: identifier mass turnMass dragMult comX comY comZ percentSubmerged");
            sb.AppendLine("#   tractionMult tractionLoss tractionBias gears maxVelocity engineAccel engineInertia driveType engineType");
            sb.AppendLine("#   brakeDecel brakeBias ABS steeringLock suspForce suspDamping suspHighSpdDamp suspUpper suspLower suspBias");
            sb.AppendLine("#   antiDive seatOffset collisionDamageMult monetaryValue modelFlags handlingFlags frontLights rearLights animGroup");
            sb.AppendLine(Line);
            sb.AppendLine();
            sb.AppendLine("# Derived from the converted model's size: mass, turnMass, dragMult, centre of mass. collisionDamageMult comes from");
            sb.AppendLine("# the vehicle profile (Damage.CollisionDamageMultiplier). Every other column is the stock " + DonorName + " (" + DonorModelId + ") line.");
            if (replacedModelId != DonorModelId)
                sb.AppendLine("# This vehicle replaces model " + replacedModelId.ToString(Inv) + ": copy the non-derived columns from that model's own handling.cfg line.");
            sb.AppendLine("#");
            sb.AppendLine("# What changes crash behaviour (tune these first):");
            sb.AppendLine("#   collisionDamageMult  how much health and panel damage an impact causes (0.2 tough .. 1.0 fragile). It also");
            sb.AppendLine("#                        decides how soon SA swaps _ok parts for _dam and lets bumpers/bonnet/boot/doors fall off.");
            sb.AppendLine("#   mass                 heavier vehicles push lighter ones and take less damage from them (damage scales with the");
            sb.AppendLine("#                        impulse received relative to this vehicle's mass).");
            sb.AppendLine("#   turnMass             resistance to spinning after an off-centre hit.");
            sb.AppendLine("#   centre of mass (Z)   lower = harder to roll over; raise it and the car rolls on side impacts.");
            sb.AppendLine("#   suspension limits    upper/lower limits set ride height and how far the body drops onto the wheels in a hard");
            sb.AppendLine("#                        landing; keep the lower limit so the wheel bottom stays at the measured wheel bottom.");
            sb.AppendLine("#   modelFlags/handlingFlags  e.g. NO_DOORS / bonnet flags change which parts SA can damage; keep the donor's.");
            sb.AppendLine("# In MTA: the generated mta_<name>/server.lua applies the same values with setModelHandling.");
            return sb.ToString();
        }
    }
}
