// Streamline: runs before Jellyfin's own code. Only in the admin's "User view" frame
// (?slviewas=1): that frame keeps its sign-in in its own corner of the browser's storage, so it
// can be signed in as the test user without touching the admin's own session in the page
// around it. Everywhere else this does nothing.
(function () {
    "use strict";
    try {
        if (!/[?&]slviewas=1(&|$)/.test(window.location.search)) {
            return;
        }
        var prefix = "streamline-viewas:";
        var real = window.localStorage;
        var proto = Storage.prototype;
        var getItem = proto.getItem;
        var setItem = proto.setItem;
        var removeItem = proto.removeItem;
        proto.getItem = function (key) {
            return getItem.call(this, this === real ? prefix + key : key);
        };
        proto.setItem = function (key, value) {
            return setItem.call(this, this === real ? prefix + key : key, value);
        };
        proto.removeItem = function (key) {
            return removeItem.call(this, this === real ? prefix + key : key);
        };
        window.__streamlineUserView = true;
    } catch (e) {
        // Without the separation the frame isn't opened as another user at all.
    }
})();

// Streamline TV mode: smart-TV browsers often claim AV1 support but decode it in software, which
// stutters. Before Jellyfin builds its playback profile, hide AV1 on TVs so the server sends
// H.264/HEVC that the TV's video chip plays. Same server work: it encodes in hardware either way.
(function () {
    "use strict";
    try {
        var forced = null;
        var param = /[?&]sltv=([01])(&|$)/.exec(window.location.search);
        if (param) {
            forced = param[1];
        } else {
            forced = window.localStorage.getItem("streamline-tv");
        }
        var tv = forced === "1" || (forced !== "0" &&
            /Tizen|Web0S|webOS|NetCast|VIDAA|Hisense|SMART-TV|SmartTV|HbbTV|Android TV|AFT[A-Z]|BRAVIA|GoogleTV/i.test(navigator.userAgent));
        if (!tv) {
            return;
        }
        var isAv1 = function (type) {
            return /av01|av1/i.test(String(type || ""));
        };
        var canPlay = HTMLMediaElement.prototype.canPlayType;
        HTMLMediaElement.prototype.canPlayType = function (type) {
            return isAv1(type) ? "" : canPlay.call(this, type);
        };
        if (window.MediaSource && MediaSource.isTypeSupported) {
            var supported = MediaSource.isTypeSupported.bind(MediaSource);
            MediaSource.isTypeSupported = function (type) {
                return isAv1(type) ? false : supported(type);
            };
        }
        window.__streamlineTv = true;
    } catch (e) {
        // Leave playback as Jellyfin decides.
    }
})();
