package arkive.tweaks;

import flash.events.Event;
import flash.utils.Dictionary;

/** Keep the game's icon pool, stack counts and timers. Only change where each slot is drawn. */
@:keep
class BuffStack {
	static inline var TWEAK = "buffstack";
	static var listening = false;
	static var support = new Dictionary();
	static var personal = new Dictionary();
	static var keepSupport = true;

	static function lookup(key:String):Dictionary {
		var ids = new Dictionary();
		var values:Array<Dynamic> = Options.get(TWEAK, key, []);
		for (value in values) {
			var id:Int = Std.int(value);
			if (id > 0)
				untyped ids[id] = true;
		}
		return ids;
	}

	static function readChoices():Void {
		keepSupport = Options.get(TWEAK, "keepSupport", true) == true;
		personal = lookup("priorityIds");
	}

	static function changed(tweak:String, key:String):Void {
		if (tweak != TWEAK && tweak != "*")
			return;
		readChoices();
		var enabled = Options.on(TWEAK);
		var tracked:Array<Dynamic> = untyped __keys__(bars);
		for (bar in tracked) {
			if (enabled) {
				bar.addEventListener(Event.ENTER_FRAME, onFrame);
				align(bar);
			} else {
				bar.removeEventListener(Event.ENTER_FRAME, onFrame);
				align(bar, false);
				untyped __delete__(buttonX, bar);
			}
		}
	}

	/** The quick slot's buff bars (QuickSLotBuffSlotManager), and where each one's group button goes. */
	static var bars = new Dictionary(true);

	static var buttonX = new Dictionary(true);

	/** QuickSLotBuffSlotManager.configUI: remember the bar, and keep its group button in place every frame. */
	public static function onBarConfigUI(self:Dynamic, args:Array<Dynamic>, result:Dynamic):Void {
		if (!listening) {
			support = lookup("supportIds");
			readChoices();
			Options.listen(changed);
			listening = true;
		}
		untyped bars[self] = true;
		self.addEventListener(Event.ENTER_FRAME, onFrame);
		align(self);
	}

	/** BaseList.updateAlign (before): lay out the quick slot's buff bars in two rows instead of the game's one. */
	public static function onUpdateAlign(self:Dynamic, args:Array<Dynamic>):Dynamic {
		var bar:Dynamic = untyped bars[self];
		if (bar != true)
			return null;
		align(self);
		return {"return": true};
	}

	static function onFrame(event:Dynamic):Void {
		placeButton(event.currentTarget);
	}

	static function align(bar:Dynamic, enabled:Bool = true):Void {
		var pool:Dynamic = bar._pool;
		if (bar.ignoreAlign == true || pool == null)
			return;
		var step:Float = bar.direction == "horizontal" ? 1 : -1;
		var margin:Float = bar.margin;
		var counts = [0, 0];
		var active:Int = pool.activeList.length;
		var itemWidth:Float = bar.itemWidth;
		var itemHeight:Float = bar.itemHeight;
		for (i in 0...active) {
			var item:Dynamic = pool.getActiveItem(i);
			if (item == null || item.data == null)
				continue;
			// Sized as the game's own align sizes them; without it a reused icon keeps whatever size it last had.
			if (itemWidth != 0 && item.width != itemWidth)
				item.width = itemWidth;
			if (itemHeight != 0 && item.height != itemHeight)
				item.height = itemHeight;
			var row = enabled ? rowOf(item.data, bar.name == "buffList") : 0;
			var column = counts[row];
			counts[row] = column + 1;
			if (item.alpha != 1)
				item.alpha = 1;
			item.x = column * (item.width + margin) * step;
			item.y = -(row * (item.height + margin));
		}
		untyped buttonX[bar] = (counts[0] * bar.perItemWidth + bar.buttonMargin) * step;
		placeButton(bar);
	}

	static function placeButton(bar:Dynamic):Void {
		var x:Dynamic = untyped buttonX[bar];
		var button:Dynamic = bar.groupBtn;
		if (x == null || button == null || button.x == x)
			return;
		button.x = x;
	}

	/** Personal pins apply only to the positive bar. Leave the original brand handling on deBuffList. */
	static function rowOf(data:Dynamic, positive:Bool):Int {
		if (!Text.has(data, "bindID"))
			return 0;
		var bind:String = data.bindID;
		if (bind == null)
			return 0;
		var parts = bind.split(":");
		if (parts.length < 2)
			return 0;
		var id = Tooltips.leadingInt(parts[0], -1);
		var builtIn:Bool = untyped support[id] == true;
		if (!positive)
			return builtIn ? 1 : 0;
		var selected:Bool = untyped personal[id] == true;
		return selected || (keepSupport && builtIn) ? 1 : 0;
	}
}
