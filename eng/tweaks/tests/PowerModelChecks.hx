import arkive.tweaks.PowerModel;

class PowerModelChecks {
	static function check(found:Float, expected:Float):Void {
		if (!(Math.abs(found - expected) < .0000001))
			throw 'Expected $expected, got $found';
	}

	static function main() {
		var rows = [1,15,1,49,10000, 2,15,2,0,7500, 2,15,3,0,5000, 2,15,1,46,6000,
			2,16,2,0,7000, 2,16,3,0,7000, 2,19,2,0,7500, 2,19,3,0,5000];
		check(PowerModel.supportLine(rows, "Ally Atk. Power Enhancement Effect", 5, false, false), .0375);
		check(PowerModel.supportLine(rows, "Ally Damage Enhancement Effect", 2, true, false), .01);
		check(PowerModel.supportLine(rows, "Brand Power", 8, false, false), .048);
		check(PowerModel.supportLine(rows, "Atk. Power", 2, false, false), 0);
		check(PowerModel.supportLine(rows, "Recovery for Party Members", 3.5, false, true), .0245);
		check(PowerModel.supportLine(rows, "Shield for Party Members", 3.5, false, false), 0);
		check(PowerModel.weighted(.8, 1.05, 1), 1.04);
		check(PowerModel.weighted(.8, 1, 1.05), 1.01);
		check(PowerModel.weighted(.8, .98, 1.08), 1);
		if (!PowerModel.counts(0, "Crit") || PowerModel.counts(1, "Crit") || !PowerModel.counts(1, "Swiftness")
			|| !PowerModel.counts(1, "Specialization") || PowerModel.counts(1, "Expertise"))
			throw "Wrong role";
	}
}
