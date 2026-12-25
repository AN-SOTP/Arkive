package arkive.tweaks;

/** Unitless ratios. The player's support total is a sum, never a single product. */
class PowerModel {
	public static function weighted(share:Float, buffRatio:Float, careRatio:Float):Float {
		return share * buffRatio + (1 - share) * careRatio;
	}

	public static function factor(rows:Array<Int>, key:Int, type:Int, a:Int, b:Int):Float {
		if (rows == null)
			return 0;
		var at = 0;
		while (at + 4 < rows.length) {
			if (rows[at] == key && rows[at + 1] == type && rows[at + 2] == a && rows[at + 3] == b)
				return rows[at + 4] / 10000;
			at += 5;
		}
		return 0;
	}

	public static function counts(role:Int, label:String):Bool {
		return label == "Specialization" || label == "Swiftness" || (role == 0 && label == "Crit");
	}

	/** The ally options use subtype 2 or 3 instead of a stat number. Type 16 prices care only. */
	public static function supportLine(rows:Array<Int>, label:String, percent:Float, bracelet:Bool, care:Bool):Float {
		var type = bracelet ? 19 : 15;
		if (care) {
			if (bracelet || (label != "Recovery for Party Members" && label != "Shield for Party Members"))
				return 0;
			return percent / 100 * factor(rows, 2, 16, label == "Recovery for Party Members" ? 2 : 3, 0);
		}
		if (label == "Brand Power")
			return percent / 100 * factor(rows, 2, type, 1, 46);
		if (label == "Ally Atk. Power Enhancement Effect" || label == "Ally Attack Power Enhancement Effect")
			return percent / 100 * factor(rows, 2, type, 2, 0);
		if (label == "Ally Damage Enhancement Effect")
			return percent / 100 * factor(rows, 2, type, 3, 0);
		return 0;
	}
}
