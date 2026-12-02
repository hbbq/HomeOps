(function () {
  function shim(target, name, value) {
    if (typeof target[name] !== "function") {
      Object.defineProperty(target, name, { configurable: true, writable: true, value });
    }
  }

  shim(Array.prototype, "at", function (index) {
    "use strict";
    const length = this.length;
    const offset = Math.trunc(index) || 0;
    const position = offset < 0 ? length + offset : offset;
    return position >= 0 && position < length ? this[position] : undefined;
  });

  shim(Array.prototype, "toSorted", function (compare) {
    "use strict";
    return Array.from(this).sort(compare);
  });

  shim(Object, "hasOwn", function (object, key) {
    return Object.prototype.hasOwnProperty.call(object, key);
  });
}());