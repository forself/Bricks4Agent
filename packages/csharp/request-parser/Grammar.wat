;; No imports, no WASI. All text positions are UTF-16 indexes, not byte addresses.
;; One fresh, zeroed page: input + NUL at 0, vocabularies at 8192..16383,
;; output records at 16384, closing-parenthesis stack at 49152.
(module
  (memory (export "memory") 1 1)

  (func $at (param $i i32) (result i32)
    (i32.load16_u (i32.mul (local.get $i) (i32.const 2))))
  (func $inc (param $i i32) (result i32) (i32.add (local.get $i) (i32.const 1)))
  (func $dec (param $i i32) (result i32) (i32.sub (local.get $i) (i32.const 1)))
  (func $range (param $c i32) (param $lo i32) (param $hi i32) (result i32)
    (i32.le_u (i32.sub (local.get $c) (local.get $lo)) (i32.sub (local.get $hi) (local.get $lo))))
  (func $either (param $c i32) (param $a i32) (param $b i32) (result i32)
    (i32.or (i32.eq (local.get $c) (local.get $a)) (i32.eq (local.get $c) (local.get $b))))
  (func $space (param $c i32) (result i32)
    (if (call $either (local.get $c) (i32.const 32) (i32.const 0xa0)) (then (return (i32.const 1))))
    (if (call $either (local.get $c) (i32.const 0x1680) (i32.const 0x3000)) (then (return (i32.const 1))))
    (if (call $range (local.get $c) (i32.const 0x2000) (i32.const 0x200a)) (then (return (i32.const 1))))
    (call $either (local.get $c) (i32.const 0x202f) (i32.const 0x205f)))
  (func $skip (param $i i32) (result i32)
    (loop $next
      (if (call $space (call $at (local.get $i)))
        (then (local.set $i (call $inc (local.get $i))) (br $next))))
    (local.get $i))

  ;; Both entry points validate the entire buffer before treating NUL as EOF.
  ;; Reject C0/C1 controls, directional overrides, line separators and lone surrogates.
  (func (export "validate") (param $size i32) (local $i i32) (local $c i32)
    (if (i32.eqz (call $range (local.get $size) (i32.const 1) (i32.const 2400))) (then unreachable))
    (loop $next
      (local.set $c (call $at (local.get $i)))
      (if (i32.lt_u (local.get $c) (i32.const 32)) (then unreachable))
      (if (call $range (local.get $c) (i32.const 0x7f) (i32.const 0x9f)) (then unreachable))
      (if (i32.eq (local.get $c) (i32.const 0x061c)) (then unreachable))
      (if (call $range (local.get $c) (i32.const 0x2028) (i32.const 0x202e)) (then unreachable))
      (if (call $range (local.get $c) (i32.const 0x2066) (i32.const 0x2069)) (then unreachable))
      (if (call $either (local.get $c) (i32.const 0x200e) (i32.const 0x200f)) (then unreachable))
      (if (call $either (local.get $c) (i32.const 0x200b) (i32.const 0xfeff)) (then unreachable))
      (if (call $range (local.get $c) (i32.const 0xdc00) (i32.const 0xdfff)) (then unreachable))
      (if (call $range (local.get $c) (i32.const 0xd800) (i32.const 0xdbff))
        (then
          (local.set $i (call $inc (local.get $i)))
          (if (i32.eqz (call $range (call $at (local.get $i)) (i32.const 0xdc00) (i32.const 0xdfff)))
            (then unreachable))))
      (local.set $i (call $inc (local.get $i)))
      (br_if $next (i32.lt_u (local.get $i) (local.get $size))))
    (if (i32.eq (call $skip (i32.const 0)) (local.get $size)) (then unreachable)))

  ;; Dictionary entries: length, token, literal. Return token and first index after
  ;; the match, or (0, original index). Only ASCII A..Z are case folded.
  (func $match (param $dict i32) (param $i i32) (result i32 i32)
    (local $len i32) (local $j i32) (local $c i32)
    (loop $word
      (local.set $len (i32.load16_u (local.get $dict)))
      (if (i32.eqz (local.get $len)) (then (return (i32.const 0) (local.get $i))))
      (local.set $j (i32.const 0))
      (block $miss
        (loop $letter
          (local.set $c (call $at (i32.add (local.get $i) (local.get $j))))
          (if (call $range (local.get $c) (i32.const 65) (i32.const 90))
            (then (local.set $c (i32.add (local.get $c) (i32.const 32)))))
          (br_if $miss (i32.ne (local.get $c)
            (i32.load16_u offset=4 (i32.add (local.get $dict) (i32.mul (local.get $j) (i32.const 2))))))
          (local.set $j (call $inc (local.get $j)))
          (br_if $letter (i32.lt_u (local.get $j) (local.get $len))))
        (return (i32.load16_u offset=2 (local.get $dict)) (i32.add (local.get $i) (local.get $len))))
      (local.set $dict (i32.add (local.get $dict) (i32.add (i32.const 4) (i32.mul (local.get $len) (i32.const 2)))))
      (br $word))
    unreachable)

  (global $count (mut i32) (i32.const 0))
  (global $depth (mut i32) (i32.const 0))
  (func $emit (param $kind i32) (param $from i32) (param $end i32) (param $secs i32) (param $until i32)
    (local $addr i32)
    (local.set $addr (i32.add (i32.const 16384) (i32.mul (global.get $count) (i32.const 12))))
    (i32.store16 (local.get $addr) (global.get $depth))
    (i32.store16 offset=2 (local.get $addr) (local.get $kind))
    (i32.store16 offset=4 (local.get $addr) (local.get $from))
    (i32.store16 offset=6 (local.get $addr) (local.get $end))
    (i32.store16 offset=8 (local.get $addr) (local.get $secs))
    (i32.store16 offset=10 (local.get $addr) (local.get $until))
    (global.set $count (call $inc (global.get $count))))

  ;; Optional duration BEFORE the media noun, e.g. "製作 3 秒短片 夜景".
  ;; Preserve the original digits and spacing; the host owns numeric policy.
  (func $duration (param $start i32) (result i32) (local $i i32)
    (local.set $i (local.get $start))
    (loop $digits
      (if (call $range (call $at (local.get $i)) (i32.const 48) (i32.const 57))
        (then (local.set $i (call $inc (local.get $i))) (br $digits))))
    (if (i32.eq (local.get $i) (local.get $start)) (then (return (i32.const 0))))
    (local.set $i (call $skip (local.get $i)))
    (if (i32.eq (call $at (local.get $i)) (i32.const 0x79d2)) ;; 秒
      (then (return (call $inc (local.get $i)))))
    (i32.const 0))

  ;; Token IDs are defined by IsolatedRequestParser.Token. Only the first
  ;; marker may select a kind; never reinterpret a value as a command.
  (func $leaf (param $i i32) (param $end i32)
    (local $kind i32) (local $next i32) (local $secs i32) (local $until i32)
    (loop $trim
      (if (i32.ge_u (local.get $i) (local.get $end)) (then unreachable))
      (if (call $space (call $at (call $dec (local.get $end))))
        (then (local.set $end (call $dec (local.get $end))) (br $trim))))

    (if (call $either (call $at (local.get $i)) (i32.const 63) (i32.const 0xff1f)) ;; ? ？
      (then
        (local.set $i (call $skip (call $inc (local.get $i))))
        (call $match (i32.const 10240) (local.get $i)) local.set $next local.set $kind
        ;; "?railway" is a question, not a rail request.
        (if (i32.or (i32.eq (local.get $next) (local.get $end)) (call $space (call $at (local.get $next))))
          (then (local.set $i (local.get $next)))
          (else (local.set $kind (i32.const 0)))))
      (else
        (call $match (i32.const 8192) (local.get $i)) local.set $i local.set $kind))
    (if (i32.eqz (local.get $kind)) (then (local.set $kind (i32.const 1)))) ;; question
    (local.set $i (call $skip (local.get $i)))

    (if (i32.eq (local.get $kind) (i32.const 10)) ;; generate: specific media or generic create
      (then
        (local.set $next (local.get $i))
        ;; Optional 一段 before a duration; leave the generic create value intact.
        (if (i32.and (i32.eq (call $at (local.get $i)) (i32.const 0x4e00))
                     (i32.eq (call $at (call $inc (local.get $i))) (i32.const 0x6bb5)))
          (then (local.set $next (call $skip (call $inc (call $inc (local.get $i)))))))
        (local.set $until (call $duration (local.get $next)))
        (if (local.get $until)
          (then
            (local.set $secs (local.get $next))
            (local.set $next (call $skip (local.get $until)))
            (if (i32.eq (call $at (local.get $next)) (i32.const 0x7684)) ;; 的
              (then (local.set $next (call $skip (call $inc (local.get $next))))))))
        (call $match (i32.const 14336) (local.get $next)) local.set $next local.set $kind
        (if (local.get $kind)
          (then
            (if (i32.and (i32.ne (local.get $secs) (i32.const 0)) (i32.ne (local.get $kind) (i32.const 8)))
              (then unreachable))
            (local.set $i (call $skip (local.get $next))))
          (else
            (local.set $kind (i32.const 9))
            (local.set $secs (i32.const 0))
            (local.set $until (i32.const 0))))))
    ;; Duration after the noun uses the same "N秒 description" output shape.
    (if (i32.and (i32.eq (local.get $kind) (i32.const 8)) (i32.eqz (local.get $until)))
      (then
        (local.set $until (call $duration (local.get $i)))
        (if (local.get $until)
          (then
            (local.set $secs (local.get $i))
            (local.set $i (call $skip (local.get $until)))))))
    (if (i32.ge_u (local.get $i) (local.get $end)) (then unreachable))
    (call $emit (local.get $kind) (local.get $i) (local.get $end) (local.get $secs) (local.get $until)))

  ;; Single-character markers are ambiguous in words like 先進 and 再生.
  ;; Keep the marker unless the next token is a step, whitespace or a boundary.
  (func $startsStep (param $i i32) (result i32) (local $c i32)
    (local.set $c (call $at (local.get $i)))
    (if (i32.or (i32.eqz (local.get $c)) (call $space (local.get $c))) (then (return (i32.const 1))))
    (if (i32.or (call $open (local.get $c)) (call $close (local.get $c))) (then (return (i32.const 1))))
    (if (call $either (local.get $c) (i32.const 59) (i32.const 0xff1b)) (then (return (i32.const 1))))
    (if (call $either (local.get $c) (i32.const 63) (i32.const 0xff1f)) (then (return (i32.const 1))))
    (call $match (i32.const 8192) (local.get $i)) drop)

  ;; A semicolon always separates steps. A comma needs an explicit connector.
  ;; Return the next step's index, or zero for ordinary punctuation.
  (func $afterSeparator (param $i i32) (result i32)
    (local $semi i32) (local $start i32) (local $next i32) (local $link i32)
    (local.set $semi (call $either (call $at (local.get $i)) (i32.const 59) (i32.const 0xff1b)))
    (if (i32.eqz (i32.or (local.get $semi)
          (call $either (call $at (local.get $i)) (i32.const 44) (i32.const 0xff0c))))
      (then (return (i32.const 0))))
    (local.set $start (call $skip (call $inc (local.get $i))))
    (call $match (i32.const 12288) (local.get $start)) local.set $next local.set $link
    (if (i32.eq (local.get $next) (call $inc (local.get $start)))
      (then
        (if (i32.eqz (call $startsStep (local.get $next)))
          (then (return (select (local.get $start) (i32.const 0) (local.get $semi)))))))
    (if (i32.or (local.get $semi) (local.get $link)) (then (return (call $skip (local.get $next)))))
    (i32.const 0))

  (func $open (param $c i32) (result i32)
    (call $either (local.get $c) (i32.const 40) (i32.const 0xff08)))
  (func $close (param $c i32) (result i32)
    (call $either (local.get $c) (i32.const 41) (i32.const 0xff09)))
  (func $push (param $level i32) (param $c i32) (result i32)
    (i32.store16 offset=49152 (i32.mul (local.get $level) (i32.const 2)) (call $inc (local.get $c)))
    (call $inc (local.get $level)))
  (func $pop (param $level i32) (param $c i32) (result i32)
    (if (i32.eqz (local.get $level)) (then unreachable))
    (local.set $level (call $dec (local.get $level)))
    (if (i32.ne (local.get $c) (i32.load16_u offset=49152 (i32.mul (local.get $level) (i32.const 2))))
      (then unreachable))
    (local.get $level))

  ;; Parentheses inside a leaf are literal. Even semicolons inside them are data.
  (func $scan (param $i i32) (result i32) (local $level i32) (local $c i32)
    (local.set $level (global.get $depth))
    (loop $char
      (local.set $c (call $at (local.get $i)))
      (if (i32.eqz (local.get $c))
        (then
          (if (i32.ne (local.get $level) (global.get $depth)) (then unreachable))
          (return (local.get $i))))
      (if (call $open (local.get $c))
        (then (local.set $level (call $push (local.get $level) (local.get $c)))))
      (if (call $close (local.get $c))
        (then
          (if (i32.eq (local.get $level) (global.get $depth)) (then (return (local.get $i))))
          (local.set $level (call $pop (local.get $level) (local.get $c)))))
      (if (i32.eq (local.get $level) (global.get $depth))
        (then (if (call $afterSeparator (local.get $i)) (then (return (local.get $i))))))
      (local.set $i (call $inc (local.get $i)))
      (br $char))
    unreachable)

  ;; Iterative preorder. A group may begin only at the start of a step.
  (func (export "parse") (result i32) (local $i i32) (local $end i32)
    (local.set $i (call $skip (i32.const 0)))
    (loop $step
      (if (i32.eq (call $at (local.get $i)) (i32.const 0x5148)) ;; 先
        (then
          (if (call $startsStep (call $inc (local.get $i)))
            (then (local.set $i (call $skip (call $inc (local.get $i))))))))
      (if (call $open (call $at (local.get $i)))
        (then
          (call $emit (i32.const 0) (i32.const 0) (i32.const 0) (i32.const 0) (i32.const 0))
          (global.set $depth (call $push (global.get $depth) (call $at (local.get $i))))
          (local.set $i (call $skip (call $inc (local.get $i))))
          (br $step)))
      (local.set $end (call $scan (local.get $i)))
      (call $leaf (local.get $i) (local.get $end))
      (local.set $i (local.get $end))
      (loop $groups
        (if (call $close (call $at (local.get $i)))
          (then
            (global.set $depth (call $pop (global.get $depth) (call $at (local.get $i))))
            (local.set $i (call $skip (call $inc (local.get $i))))
            (br $groups))))
      (if (i32.eqz (call $at (local.get $i)))
        (then
          (if (global.get $depth) (then unreachable))
          (return (global.get $count))))
      (local.set $i (call $afterSeparator (local.get $i)))
      (if (i32.eqz (local.get $i)) (then unreachable))
      (br $step))
    unreachable)
)
