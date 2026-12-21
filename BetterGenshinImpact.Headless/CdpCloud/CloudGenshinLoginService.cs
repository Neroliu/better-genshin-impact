using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterGenshinImpact.Headless.CdpCloud;

/// <summary>
/// 云原神（<c>https://ys.mihoyo.com/cloud/</c>）页面状态机与米哈游通行证登录控制器：
/// 对齐 March7thAssistant / SRAServer（米游社扫码登录）与 OK-WW（手机号短信 + 图形验证码交互）。
/// </summary>
public sealed class CloudGenshinLoginService
{
    private readonly CdpBrowserSession _session;
    private readonly ILogger<CloudGenshinLoginService> _logger;
    private byte[]? _lastQrPng;
    private string _lastQrUrl = string.Empty;
    private DateTimeOffset? _lastQrCapturedAt;
    private byte[]? _lastCaptchaPng;
    private string _cachedAccountTag = string.Empty;
    private CloudQuotaInfo? _lastCloudQuota;
    private static readonly SemaphoreSlim AgreementAcceptGate = new(1, 1);
    private static readonly SemaphoreSlim OverlayDismissGate = new(1, 1);

    public sealed record CloudOverlayProbe(
        bool Found,
        string Kind,
        string Label,
        string Snippet,
        (double X, double Y, double Width, double Height)? ClickRect);

    public sealed record CloudOverlayDismissResult(
        bool Found,
        int DismissedCount,
        string LastKind,
        string LastLabel);

    /// <summary>
    /// 探测云原神页面可能遮挡识别或阻断进流的安全引导/提示遮罩：
    /// 1. 进流后的全屏侧边栏引导遮罩（<c>.game-menu-setting-guide</c> / <c>.game-menu-setting-guide__step-btn</c>，1/3→2/3→3/3）；
    /// 2. 收藏/桌面引导关闭按钮（<c>div.guide-close-btn__x</c> / <c>.guide-card__close-btn</c>）；
    /// 3. 加载就绪后的手动开始按钮（<c>.game-loading__btn</c>，仅在 <c>includeLoadingBtn=true</c> 时）；
    /// 4. 仅含「我知道了 / 确定」的安全通知浮层（<c>.home-noti-gift__confirm</c> / <c>.game-noti__button</c>），
    ///    严格排除付费、充值、退出登录、时长不足、断线报错等危险弹窗。
    /// </summary>
    internal const string InspectCloudOverlayJs = """
        (includeLoadingBtn) => {
          const visible = el => {
            if (!el || el.nodeType !== 1) return false;
            const rects = el.getClientRects();
            if (!rects || !rects.length) return false;
            const st = getComputedStyle(el);
            if (!st || st.visibility === 'hidden' || st.display === 'none' || Number(st.opacity || '1') <= 0) return false;
            const r = el.getBoundingClientRect();
            return Boolean(r && r.width >= 2 && r.height >= 2);
          };
          const rectOf = el => {
            if (!el || !visible(el)) return null;
            const r = el.getBoundingClientRect();
            if (!r || r.width <= 0 || r.height <= 0) return null;
            return { x: r.x, y: r.y, width: r.width, height: r.height };
          };
          const isOccludedByLoginIframe = rect => {
            if (!rect) return false;
            try {
              const cx = rect.x + rect.width / 2;
              const cy = rect.y + rect.height / 2;
              const topEl = document.elementFromPoint(cx, cy);
              if (!topEl) return false;
              if (topEl.id === 'mihoyo-login-platform-iframe') return true;
              if (topEl.tagName === 'IFRAME' && /mihoyo\.com/i.test(topEl.getAttribute('src') || '')) return true;
              return Boolean(topEl.closest && topEl.closest('#mihoyo-login-platform-iframe'));
            } catch (_) {
              return false;
            }
          };
          const normText = el => ((el && (el.innerText || el.textContent)) || '').replace(/\s+/g, ' ').trim();
          const hasAny = (text, list) => list.some(kw => text.includes(kw));

          const DANGEROUS_KEYWORDS = [
            '立即支付', '继续购买', '去充值', '充值', '购买', '支付', '付款',
            '畅玩卡', '原点', '星云币', '米云币',
            '退出登录', '注销', '删除账号', '解绑', '重新登录', '账号在另一处',
            '时长不足', '时长已耗尽', '游戏时间已耗尽',
            '加载失败', '网络中断', '连接中断', '连接已断开', '安全验证',
            '是否确认退出游戏', '退出排队', '退出游戏'
          ];

          // 1. 进流后全屏侧边栏引导遮罩（rgba(0,0,0,.6), z-index:1999, 3步点击关闭）
          const settingGuides = Array.from(document.querySelectorAll('.game-menu-setting-guide')).filter(visible);
          if (settingGuides.length) {
            const guide = settingGuides[0];
            const stepBtn = Array.from(guide.querySelectorAll('.game-menu-setting-guide__step-btn')).find(visible) || null;
            const clickEl = stepBtn || guide;
            const rect = rectOf(clickEl);
            if (rect && !isOccludedByLoginIframe(rect)) {
              return {
                found: true,
                kind: 'game_menu_setting_guide',
                label: (stepBtn ? normText(stepBtn) : 'game-menu-setting-guide').slice(0, 80),
                snippet: normText(guide).slice(0, 160),
                click_rect: rect
              };
            }
          }

          // 2. 收藏/添加桌面引导关闭按钮
          const guideClose = Array.from(
            document.querySelectorAll('div.guide-close-btn__x, .guide-card__close-btn, .guide-close-btn')
          ).find(visible);
          if (guideClose) {
            const rect = rectOf(guideClose);
            if (rect && !isOccludedByLoginIframe(rect)) {
              return {
                found: true,
                kind: 'guide_close_btn',
                label: 'guide-close-btn',
                snippet: normText(guideClose.closest('.clg-collect-guide-popup, .guide-card') || guideClose).slice(0, 160),
                click_rect: rect
              };
            }
          }

          // 3. 加载完成后需要点击的“开始游戏”按钮（.game-loading__btn）
          if (includeLoadingBtn) {
            const loadingBtns = Array.from(
              document.querySelectorAll('.game-loading .game-loading__btn, button.game-loading__btn, div.game-loading__btn')
            ).filter(visible);
            for (const btn of loadingBtns) {
              const btnText = normText(btn);
              const container = btn.closest('.game-loading') || btn.parentElement || btn;
              const containerText = normText(container);
              if (hasAny(containerText, DANGEROUS_KEYWORDS)) continue;
              if (btnText === '开始游戏' || btnText === '进入游戏' || btnText === 'Start Game') {
                const rect = rectOf(btn);
                if (rect && !isOccludedByLoginIframe(rect)) {
                  return {
                    found: true,
                    kind: 'game_loading_start_btn',
                    label: btnText,
                    snippet: containerText.slice(0, 160),
                    click_rect: rect
                  };
                }
              }
            }
          }

          // 4. 安全的“我知道了”通知浮层（绝不误触付费/退出/断线/时长不足弹窗）
          const SAFE_NOTICE_LABELS = ['我知道了', '知道了', '确定', '确认'];
          const noticeBtns = Array.from(
            document.querySelectorAll('.home-noti-gift__confirm, .game-noti__button, .game-noti .ack')
          ).filter(visible);
          for (const btn of noticeBtns) {
            if (btn.closest && btn.closest('.user-agreement-dialog, .user-agreement-refuse-dialog, .user-ugc-bbs-agreement-dialog')) continue;
            const rawText = normText(btn);
            const baseText = rawText.replace(/[。！!]+$/g, '').trim();
            if (!SAFE_NOTICE_LABELS.includes(baseText)) continue;
            const container = btn.closest('.home-noti-gift, .home-noti-gift-overlay__wrapper, .game-noti, [role="dialog"], .van-dialog') || btn.parentElement || btn;
            const containerText = normText(container);
            if (hasAny(containerText, DANGEROUS_KEYWORDS)) continue;
            const rect = rectOf(btn);
            if (rect && !isOccludedByLoginIframe(rect)) {
              return {
                found: true,
                kind: 'safe_notice_overlay',
                label: rawText.slice(0, 80),
                snippet: containerText.slice(0, 160),
                click_rect: rect
              };
            }
          }

          return { found: false };
        }
        """;

    internal static string BuildInspectCloudOverlayInvocation(bool includeLoadingBtn)
        => $"({InspectCloudOverlayJs})({(includeLoadingBtn ? "true" : "false")})";

    internal static bool ShouldClickCloudOverlayProbe(CloudOverlayProbe probe)
        => probe.Found
           && !string.IsNullOrWhiteSpace(probe.Kind)
           && probe.ClickRect is { Width: > 0, Height: > 0 };

    internal static CloudOverlayProbe ParseCloudOverlayProbe(JsonObject? obj)
    {
        if (obj is null || !(obj["found"]?.GetValue<bool>() ?? false))
        {
            return new CloudOverlayProbe(
                Found: false,
                Kind: string.Empty,
                Label: string.Empty,
                Snippet: string.Empty,
                ClickRect: null);
        }

        return new CloudOverlayProbe(
            Found: true,
            Kind: obj["kind"]?.GetValue<string>() ?? string.Empty,
            Label: obj["label"]?.GetValue<string>() ?? string.Empty,
            Snippet: obj["snippet"]?.GetValue<string>() ?? string.Empty,
            ClickRect: ParseRect(obj["click_rect"] as JsonObject));
    }

    public sealed record AgreementModalProbe(
        bool Found,
        string Kind,
        string Title,
        string Snippet,
        bool Scrolled,
        bool CheckboxClicked,
        string ButtonText,
        string ButtonBaseText,
        bool Disabled,
        bool Countdown,
        (double X, double Y, double Width, double Height)? ButtonRect);

    public sealed record AgreementAcceptanceResult(
        bool Found,
        bool Accepted,
        string Scope,
        string Kind,
        string ButtonText,
        string Title,
        bool PendingCountdown,
        bool Disabled);

    /// <summary>
    /// 面向 <c>ys.mihoyo.com/cloud</c> 主文档（含 miHoYo Combo SDK <c>.combo-dialog.van-dialog.user-agreement-dialog</c> /
    /// <c>.user-agreement-refuse-dialog</c> / <c>.user-ugc-bbs-agreement-dialog</c>）与
    /// <c>#mihoyo-login-platform-iframe</c>（Element Plus <c>.el-message-box</c> / Vant <c>.login-platform-mobile-dialog</c>）
    /// 的协议弹窗探测、滚动与复选框准备脚本。
    /// 严格限定于可见弹窗容器，绝不误触登录卡片内联链接或拒绝/取消/退出/付费/注销类弹窗。
    /// </summary>
    internal const string InspectAgreementModalJs = """
        (isLoginIframe) => {
          const visible = el => {
            if (!el || el.nodeType !== 1) return false;
            const rects = el.getClientRects();
            if (!rects || !rects.length) return false;
            const st = getComputedStyle(el);
            if (!st || st.visibility === 'hidden' || st.display === 'none' || Number(st.opacity || '1') <= 0) return false;
            const r = el.getBoundingClientRect();
            return Boolean(r && r.width >= 2 && r.height >= 2);
          };
          const normText = el => ((el && (el.innerText || el.textContent)) || '').replace(/\s+/g, ' ').trim();
          const hasAny = (text, list) => list.some(kw => text.includes(kw));

          const DANGEROUS_KEYWORDS = [
            '立即支付', '继续购买', '去充值', '充值', '购买', '支付', '付款',
            '畅玩卡', '原点', '星云币', '米云币',
            '退出登录', '注销', '删除账号', '解绑', '重新登录', '账号在另一处',
            '时长不足', '时长已耗尽', '游戏时间已耗尽', '免费时长',
            '加载失败', '网络中断', '安全验证', '是否确认退出游戏', '退出排队'
          ];
          const STRONG_AGREEMENT_KEYWORDS = [
            '用户协议', '隐私政策', '隐私条款', '隐私保护', '个人信息保护',
            '儿童隐私', '游戏协议', '服务条款', '服务协议', '服务使用须知',
            '第三方信息共享', '免责声明', '使用协议'
          ];
          const SECONDARY_AGREEMENT_KEYWORDS = ['未成年人'];
          const AGREEMENT_CONTEXT_KEYWORDS = ['同意', '接受', '阅读', '协议', '隐私'];
          const REJECT_BUTTON_KEYWORDS = ['拒绝', '不同意', '取消', '退出', '暂不', '返回', '关闭', '放弃', '不再'];
          const ACCEPT_PRIMARY_LABELS = [
            '同意并继续', '同意并登录', '同意并进入', '同意并开始',
            '我已阅读并同意', '已阅读并同意', '阅读并同意', '确认并同意', '同意协议'
          ];
          const ACCEPT_SECONDARY_LABELS = ['接受', '同意', '重新阅读'];
          const ACCEPT_FALLBACK_LABELS = ['确认', '确定', '继续'];

          const LOGIN_CARD_MARKERS = [
            'img.qr-loaded', '.qr-wrap', '.qr-login-btn', '.qr-login-btn--wrapper',
            'input[type="tel"]', 'input[type="password"]',
            'input[placeholder*="手机"]', 'input[placeholder*="验证码"]'
          ];
          const LOGIN_CARD_TEXTS = ['获取验证码', '发送验证码', '扫码登录', '使用米游社', '手机短信登录', '账号密码登录'];

          const STRICT_MODAL_SELECTORS = [
            '.combo-dialog.van-dialog.user-agreement-refuse-dialog',
            '.user-agreement-refuse-dialog',
            '.combo-dialog.van-dialog.user-agreement-dialog',
            '.user-agreement-dialog',
            '.user-ugc-bbs-agreement-dialog',
            '.el-message-box',
            '.van-dialog',
            '.combo-dialog',
            '.el-dialog',
            '.mhy-dialog',
            '.clg-dialog',
            '.clg-confirm-dialog',
            '[role="dialog"]',
            '[aria-modal="true"]'
          ];
          const GENERIC_MODAL_SELECTORS = ['[class*="modal"]', '[class*="dialog"]'];
          const isModalRootClass = cls => {
            if (!cls || typeof cls !== 'string') return false;
            const tokens = cls.trim().split(/\s+/);
            return tokens.some(tok => {
              if (!/(modal|dialog)/i.test(tok)) return false;
              if (tok.includes('__')) return false;
              if (/(?:^|[-_])(overlay|mask|backdrop|header|title|body|content|message|footer|btns?|close|cancel|confirm|icon|text|scroll)$/i.test(tok)) return false;
              return true;
            });
          };

          const rawCandidates = [];
          const strictRoots = new Set();
          const seen = new Set();
          const addCandidate = (el, isStrict) => {
            if (seen.has(el)) return;
            seen.add(el);
            if (!visible(el)) return;
            if (el === document.body || el === document.documentElement || el.id === 'app') return;
            if (el.classList && (el.classList.contains('game-player') || el.classList.contains('home-wrapper') || el.classList.contains('welcome-wrapper'))) return;
            if (!isStrict) {
              const cls = typeof el.className === 'string' ? el.className : '';
              if (!isModalRootClass(cls)) return;
              // 若已位于明确弹窗根节点内部，则不再把其子节点当作独立弹窗
              for (const root of strictRoots) {
                if (root !== el && root.contains(el)) return;
              }
            }
            if (isStrict) strictRoots.add(el);
            rawCandidates.push(el);
          };

          for (const sel of STRICT_MODAL_SELECTORS) {
            let list;
            try { list = document.querySelectorAll(sel); } catch (_) { continue; }
            for (const el of list) addCandidate(el, true);
          }
          for (const sel of GENERIC_MODAL_SELECTORS) {
            let list;
            try { list = document.querySelectorAll(sel); } catch (_) { continue; }
            for (const el of list) addCandidate(el, false);
          }

          // 优先取最内层的真实弹窗根节点，避免选中外层全屏遮罩包装节点
          const candidates = rawCandidates.filter(el => !rawCandidates.some(other => other !== el && el.contains(other)));

          const matched = [];
          for (const modal of candidates) {
            const text = normText(modal);
            if (!text || text.length > 30000) continue;

            const isExplicitRefuse = Boolean(modal.classList && modal.classList.contains('user-agreement-refuse-dialog'));
            const isExplicitAgreement = Boolean(
              modal.classList && (
                modal.classList.contains('user-agreement-dialog')
                || modal.classList.contains('user-ugc-bbs-agreement-dialog')
              )
            );
            const isExplicitCombo = isExplicitRefuse || isExplicitAgreement;

            if (isLoginIframe && !isExplicitCombo) {
              const hasLoginMarker = LOGIN_CARD_MARKERS.some(sel => {
                try { return Array.from(modal.querySelectorAll(sel)).some(visible); } catch (_) { return false; }
              });
              if (hasLoginMarker || hasAny(text, LOGIN_CARD_TEXTS)) continue;
            }

            if (!isExplicitCombo && hasAny(text, DANGEROUS_KEYWORDS)) continue;

            const isRefuseText = text.includes('请阅读并同意用户协议与隐私条款后') || text.includes('请您阅读并同意服务使用须知后');
            const isAgreementByText = hasAny(text, STRONG_AGREEMENT_KEYWORDS)
              || isRefuseText
              || (hasAny(text, SECONDARY_AGREEMENT_KEYWORDS) && hasAny(text, AGREEMENT_CONTEXT_KEYWORDS));

            if (!isExplicitCombo && !isAgreementByText) continue;

            let priority = 300;
            if (isExplicitRefuse || isRefuseText) priority = 1000;
            else if (isExplicitAgreement) priority = 900;
            else if (modal.matches && modal.matches('.el-message-box, .van-dialog, .combo-dialog, .el-dialog, .mhy-dialog, .clg-dialog, .clg-confirm-dialog')) priority = 500;
            else if (modal.getAttribute('role') === 'dialog' || modal.getAttribute('aria-modal') === 'true') priority = 400;

            const zRaw = Number.parseInt(getComputedStyle(modal).zIndex || '0', 10);
            const zIndex = Number.isFinite(zRaw) ? zRaw : 0;

            let kind = 'generic_agreement_dialog';
            if (isExplicitRefuse || isRefuseText) kind = 'combo_agreement_refuse_dialog';
            else if (modal.classList && modal.classList.contains('user-ugc-bbs-agreement-dialog')) kind = 'combo_ugc_bbs_agreement_dialog';
            else if (isExplicitAgreement || (modal.classList && (modal.classList.contains('combo-dialog') || modal.classList.contains('van-dialog')) && !isLoginIframe)) kind = 'combo_agreement_dialog';
            else if (isLoginIframe) kind = 'login_iframe_agreement_dialog';

            matched.push({ modal, text, priority, zIndex, kind });
          }

          if (!matched.length) {
            return { found: false };
          }

          matched.sort((a, b) => (b.priority - a.priority) || (b.zIndex - a.zIndex));
          const chosen = matched[0];
          const modal = chosen.modal;

          // 1. 滚动弹窗内可滚动协议正文到底部并触发 scroll 事件
          let scrolled = false;
          const scrollTargets = [modal, ...Array.from(modal.querySelectorAll('div, section, article, main, p, ul'))];
          for (const stEl of scrollTargets) {
            if (!visible(stEl)) continue;
            try {
              if (stEl.scrollHeight > stEl.clientHeight + 8 && stEl.scrollTop < stEl.scrollHeight - stEl.clientHeight - 2) {
                stEl.scrollTop = stEl.scrollHeight;
                stEl.dispatchEvent(new Event('scroll', { bubbles: true }));
                scrolled = true;
              }
            } catch (_) {}
          }

          // 2. 勾选弹窗内未勾选的复选框（严格只点复选框本体，绝不点 <label> 内文字 span 或 <a> 链接，且已勾选绝不反选）
          let checkboxClicked = false;
          const handledWrappers = new Set();
          const isCheckedByClass = el => {
            if (!el || !el.classList) return false;
            return el.classList.contains('is-checked')
              || el.classList.contains('van-checkbox__icon--checked')
              || el.classList.contains('checked')
              || el.getAttribute('aria-checked') === 'true';
          };

          for (const cb of modal.querySelectorAll('input[type="checkbox"]')) {
            const wrapper = cb.closest('.el-checkbox, .van-checkbox, [role="checkbox"], label') || cb;
            if (handledWrappers.has(wrapper)) continue;
            if (cb.disabled) { handledWrappers.add(wrapper); continue; }
            const elInput = cb.closest('.el-checkbox__input');
            const vanIcon = wrapper.querySelector ? wrapper.querySelector('.van-checkbox__icon') : null;
            if (cb.checked || isCheckedByClass(elInput) || isCheckedByClass(wrapper) || isCheckedByClass(vanIcon)) {
              handledWrappers.add(wrapper);
              continue;
            }
            const clickTarget = (elInput && elInput.querySelector('.el-checkbox__inner') && visible(elInput.querySelector('.el-checkbox__inner')))
              ? elInput.querySelector('.el-checkbox__inner')
              : (elInput && visible(elInput))
                ? elInput
                : (vanIcon && visible(vanIcon))
                  ? vanIcon
                  : (visible(cb) ? cb : null);
            if (clickTarget) {
              try {
                clickTarget.click();
                checkboxClicked = true;
              } catch (_) {}
              handledWrappers.add(wrapper);
            }
          }

          for (const custom of modal.querySelectorAll('[role="checkbox"], .el-checkbox__input, .van-checkbox__icon')) {
            const wrapper = custom.closest('.el-checkbox, .van-checkbox, [role="checkbox"], label') || custom;
            if (handledWrappers.has(wrapper)) continue;
            if (custom.tagName === 'A' || (custom.closest && custom.closest('a'))) continue;
            if (custom.querySelector && custom.querySelector('a')) {
              const iconOnly = custom.querySelector('.van-checkbox__icon, .el-checkbox__inner, .el-checkbox__input');
              if (!iconOnly) continue;
            }
            if (!visible(custom)) continue;
            if (custom.getAttribute('aria-disabled') === 'true'
                || (custom.classList && (custom.classList.contains('is-disabled') || custom.classList.contains('disabled')))) {
              handledWrappers.add(wrapper);
              continue;
            }
            if (isCheckedByClass(custom) || isCheckedByClass(wrapper)) {
              handledWrappers.add(wrapper);
              continue;
            }
            const iconChild = custom.querySelector ? custom.querySelector('.van-checkbox__icon, .el-checkbox__inner') : null;
            const target = (iconChild && visible(iconChild)) ? iconChild : custom;
            try {
              target.click();
              checkboxClicked = true;
            } catch (_) {}
            handledWrappers.add(wrapper);
          }

          // 3. 定位弹窗内主同意/接受按钮（严格排除取消/拒绝/退出按钮与 <a> 链接，并识别 disabled / 倒计时状态）
          const buttonSelector = 'button, [role="button"], .van-dialog__confirm, .van-button, .el-button, [class*="confirm"], [class*="agree"], [class*="accept"], [class*="btn"]';
          const btnCandidates = [];
          const seenBtns = new Set();
          for (const rawEl of modal.querySelectorAll(buttonSelector)) {
            if (rawEl.tagName === 'A' || (rawEl.closest && rawEl.closest('a'))) continue;
            const outerBtn = rawEl.closest ? rawEl.closest('button, [role="button"], .van-button, .el-button') : null;
            const el = (outerBtn && modal.contains(outerBtn)) ? outerBtn : rawEl;
            if (seenBtns.has(el)) continue;
            seenBtns.add(el);
            if (!visible(el)) continue;
            // 跳过包含其他按钮的外层按钮组容器（如 .van-dialog__footer / .el-message-box__btns）
            const nestedBtn = el.querySelector && el.querySelector('button, [role="button"], .van-button, .el-button');
            if (nestedBtn && nestedBtn !== el) continue;

            const cls = typeof el.className === 'string' ? el.className : '';
            const isCancelClass = (el.classList && el.classList.contains('van-dialog__cancel'))
              || (/(?:^|[-_\s])(cancel|reject|refuse|quit|exit|close)(?:$|[-_\s])/i.test(cls)
                  && !/(confirm|agree|accept)/i.test(cls));
            if (isCancelClass) continue;

            const rawText = normText(el);
            if (!rawText || rawText.length > 24) continue;
            if (hasAny(rawText, REJECT_BUTTON_KEYWORDS)) continue;

            const countdownMatch = rawText.match(/^(.+?)\s*[\(（]\s*(\d+)\s*[s秒]?\s*[\)）]$/i);
            const countdown = Boolean(countdownMatch);
            const baseText = (countdownMatch ? countdownMatch[1] : rawText).replace(/[。！!]+$/g, '').trim();

            let score = 0;
            if (ACCEPT_PRIMARY_LABELS.includes(baseText)) score = 300;
            else if (ACCEPT_SECONDARY_LABELS.includes(baseText)) score = 200;
            else if (ACCEPT_FALLBACK_LABELS.includes(baseText)) score = 100;
            else continue;

            if (el.classList && (el.classList.contains('van-dialog__confirm') || el.classList.contains('el-button--primary'))) score += 20;
            if (el.tagName === 'BUTTON') score += 10;

            const disabled = Boolean(
              el.disabled
              || el.getAttribute('aria-disabled') === 'true'
              || (el.classList && (el.classList.contains('is-disabled') || el.classList.contains('van-button--disabled') || el.classList.contains('disabled')))
            );
            if (disabled || countdown) score -= 50;

            btnCandidates.push({ el, rawText, baseText, disabled, countdown, score });
          }

          btnCandidates.sort((a, b) => b.score - a.score);
          const best = btnCandidates[0] || null;
          let buttonRect = null;
          if (best) {
            if (!best.disabled && !best.countdown) {
              try { best.el.scrollIntoView({ block: 'center', inline: 'center' }); } catch (_) {}
            }
            const r = best.el.getBoundingClientRect();
            if (r && r.width > 0 && r.height > 0) {
              buttonRect = { x: r.x, y: r.y, width: r.width, height: r.height };
            }
          }

          const headerEl = modal.querySelector('.van-dialog__header, .el-message-box__title, .el-dialog__title, [class*="title"], h1, h2, h3');
          const titleText = (headerEl && visible(headerEl)) ? normText(headerEl) : '';

          return {
            found: true,
            kind: chosen.kind,
            title: titleText.slice(0, 120),
            snippet: chosen.text.slice(0, 160),
            scrolled,
            checkbox_clicked: checkboxClicked,
            button_text: best ? best.rawText : '',
            button_base_text: best ? best.baseText : '',
            disabled: best ? best.disabled : false,
            countdown: best ? best.countdown : false,
            button_rect: buttonRect
          };
        }
        """;

    internal static string BuildInspectAgreementModalInvocation(bool isLoginIframe)
        => $"({InspectAgreementModalJs})({(isLoginIframe ? "true" : "false")})";

    internal static bool ShouldClickAgreementProbe(AgreementModalProbe probe)
        => probe.Found
           && !probe.Disabled
           && !probe.Countdown
           && !string.IsNullOrWhiteSpace(probe.ButtonText)
           && probe.ButtonRect is { Width: > 0, Height: > 0 };

    internal static AgreementModalProbe ParseAgreementModalProbe(JsonObject? obj)
    {
        if (obj is null || !(obj["found"]?.GetValue<bool>() ?? false))
        {
            return new AgreementModalProbe(
                Found: false,
                Kind: string.Empty,
                Title: string.Empty,
                Snippet: string.Empty,
                Scrolled: false,
                CheckboxClicked: false,
                ButtonText: string.Empty,
                ButtonBaseText: string.Empty,
                Disabled: false,
                Countdown: false,
                ButtonRect: null);
        }

        return new AgreementModalProbe(
            Found: true,
            Kind: obj["kind"]?.GetValue<string>() ?? string.Empty,
            Title: obj["title"]?.GetValue<string>() ?? string.Empty,
            Snippet: obj["snippet"]?.GetValue<string>() ?? string.Empty,
            Scrolled: obj["scrolled"]?.GetValue<bool>() ?? false,
            CheckboxClicked: obj["checkbox_clicked"]?.GetValue<bool>() ?? false,
            ButtonText: obj["button_text"]?.GetValue<string>() ?? string.Empty,
            ButtonBaseText: obj["button_base_text"]?.GetValue<string>() ?? string.Empty,
            Disabled: obj["disabled"]?.GetValue<bool>() ?? false,
            Countdown: obj["countdown"]?.GetValue<bool>() ?? false,
            ButtonRect: ParseRect(obj["button_rect"] as JsonObject));
    }

    public CloudQuotaInfo? LastCloudQuota => _lastCloudQuota;

    public event Action<CloudQuotaInfo>? QuotaObserved;

    private const string InspectStateJs = """
        (() => {
          const visible = el => {
            if (!el) return false;
            const rects = el.getClientRects();
            if (!rects || !rects.length) return false;
            const style = getComputedStyle(el);
            return style.visibility !== 'hidden' && style.display !== 'none' && Number(style.opacity || '1') > 0;
          };
          const hasVisible = sel => {
            try { return Array.from(document.querySelectorAll(sel)).some(visible); } catch (_) { return false; }
          };
          const firstVisibleText = sels => {
            for (const sel of sels) {
              try {
                for (const el of document.querySelectorAll(sel)) {
                  if (visible(el)) {
                    const t = (el.innerText || el.textContent || '').trim();
                    if (t) return t;
                  }
                }
              } catch (_) {}
            }
            return '';
          };
          const findText = keywords => {
            const nodes = document.querySelectorAll('div, span, p, button, h1, h2, h3');
            for (const el of nodes) {
              if (!visible(el)) continue;
              const t = (el.textContent || '').trim();
              if (!t || t.length > 60) continue;
              for (const kw of keywords) {
                if (t.includes(kw)) return t;
              }
            }
            return '';
          };

          const url = location.href || '';
          const readyState = document.readyState || '';
          const onCloudPage = /ys\.mihoyo\.com\/cloud/i.test(url);
          const sdk = window.__ysInputInject?.status ? (() => { try { return window.__ysInputInject.status(); } catch (e) { return { error: String(e) }; } })() : null;
          const rtcOpen = Boolean(sdk && sdk.rtcDataChannelState === 'open' && sdk.gameDataStarted === true);

          const hasLoginIframe = hasVisible('#mihoyo-login-platform-iframe')
            || hasVisible('iframe[src*="user.mihoyo.com"]')
            || hasVisible('iframe[src*="account.mihoyo.com"]')
            || hasVisible('iframe[src*="passport.mihoyo.com"]')
            || hasVisible('iframe[src*="passport-api"]')
            || hasVisible('iframe[src*="mihoyo.com"][src*="login"]');

          // 仅识别真实云游戏视频流（.game-player / #cloud-game-container video / 含 WebRTC srcObject 的大尺寸 video），
          // 避免未登录落地页的背景宣传 <video> 误判为 game_running / logged_in=true。
          const hasWebRtcVideo = (() => {
            try {
              for (const v of document.querySelectorAll('video')) {
                if (!visible(v) || !v.srcObject) continue;
                const r = v.getBoundingClientRect();
                if (r && r.width >= 320 && r.height >= 180) return true;
              }
            } catch (_) {}
            return false;
          })();
          const hasGameVideo = hasVisible('.game-player') || hasVisible('#cloud-game-container video') || hasWebRtcVideo;

          // 仅识别云游戏流加载状态（.game-loading / 正在为您准备游戏），避免 SPA 首屏通用“正在加载”误判 logged_in=true。
          const hasLoading = hasVisible('.game-loading') || Boolean(findText(['正在为您准备游戏']));
          const hasQueue = hasVisible("[class*='waiting-in-queue']") || Boolean(findText(['排队中', '当前排队', '前方还有']));
          const hasSelectQueue = hasVisible("[aria-labelledby*='请选择排队队列']") || Boolean(findText(['请选择排队队列', '快速通道', '普通队列']));
          const hasDisconnected = Boolean(findText(['连接中断', '连接已断开', '重新连接']));
          const enterAvailable = hasVisible('div.wel-card__content--start');
          const enterBtnText = findText(['开始游戏', '进入游戏']) || (enterAvailable ? '开始游戏' : '');

          // 仅匹配明确的米哈游通行证/云游戏账号 ID 元素，避免 [class*="aid"]/[class*="uid"] 误匹配 paid/guide/fluid 等样式。
          const aidText = firstVisibleText([
            'div.user-aid.wel-card__aid',
            '.user-aid',
            '.wel-card__aid',
            '[class*="user-aid"]',
            '[class*="user-uid"]',
            '[class*="account-id"]'
          ]);
          const hasLogout = Boolean(findText(['退出登录', '切换账号']));

          // 仅在位于云原神页面且未显示登录弹窗时，依据真实已提交的登录态标志判定 loggedIn。
          const hasAuthEvidence = rtcOpen || hasGameVideo || hasQueue || hasSelectQueue || hasLoading || Boolean(aidText) || hasLogout;
          const loggedIn = onCloudPage && !hasLoginIframe && hasAuthEvidence;

          let state = 'loading';
          if (!onCloudPage) state = 'loading';
          else if (rtcOpen) state = 'game_running';
          else if (hasDisconnected) state = 'disconnected';
          else if (hasGameVideo) state = 'game_running';
          else if (hasLoading) state = 'game_loading';
          else if (hasSelectQueue) state = 'select_queue';
          else if (hasQueue) state = 'in_queue';
          else if (hasLoginIframe) state = 'login';
          else if (loggedIn && enterBtnText) state = 'signed_in_lobby';
          else if (loggedIn) state = 'lobby';
          else if (enterBtnText) state = 'lobby';

          const walletEl = document.querySelector('.wel-card__content--wallet, .wallet-card, [class*="wallet"]');
          const walletRendered = Boolean(walletEl && visible(walletEl) && (walletEl.innerText || walletEl.textContent || '').trim());
          const walletText = walletRendered
            ? (walletEl.innerText || walletEl.textContent || '').trim().slice(0, 1200)
            : firstVisibleText(['.welcome-wrapper', '.wel-card__content']).slice(0, 1200);
          const freeRaw = firstVisibleText(['.wel-card__content--wallet .wallet-item.ft', '.wallet-item.ft']);
          const paidRaw = firstVisibleText(['.wel-card__content--wallet .wallet-item.coin', '.wallet-item.coin']);
          const passRaw = firstVisibleText([
            '.wel-card__content--wallet .wallet-item.card',
            '.wel-card__content--wallet .wallet-item.pass',
            '.wel-card__content--wallet .wallet-item.vip',
            '.wel-card__content--wallet [class*="pass"]',
            '[class*="changwan"]'
          ]);
          const dialogTexts = [];
          for (const sel of ["[aria-labelledby='温馨提示']", "[role='dialog']", ".el-dialog", ".mhy-dialog", ".el-message-box", "[class*='modal']", "[class*='dialog']"]) {
            try {
              for (const el of document.querySelectorAll(sel)) {
                if (visible(el)) {
                  const t = (el.innerText || el.textContent || '').trim();
                  if (t && !dialogTexts.includes(t)) dialogTexts.push(t.slice(0, 600));
                }
              }
            } catch (_) {}
          }
          const walletSnippet = document.body ? (document.body.innerText || '').slice(0, 2000) : '';
          return {
            url,
            ready_state: readyState,
            state,
            logged_in: loggedIn,
            has_login_iframe: hasLoginIframe,
            aid: aidText,
            enter_text: enterBtnText,
            rtc_state: sdk?.rtcDataChannelState ?? null,
            game_data_started: sdk?.gameDataStarted ?? null,
            sdk_error: sdk?.error ?? null,
            wallet_snippet: walletSnippet,
            wallet_text: walletText,
            wallet_rendered: walletRendered,
            free_raw: freeRaw,
            paid_raw: paidRaw,
            pass_raw: passRaw,
            dialog_text: dialogTexts.join('\n')
          };
        })()
        """;

    public CloudGenshinLoginService(CdpBrowserSession session, ILogger<CloudGenshinLoginService> logger)
    {
        _session = session;
        _logger = logger;
    }

    public void ClearCache()
    {
        _lastQrPng = null;
        _lastQrUrl = string.Empty;
        _lastQrCapturedAt = null;
        _lastCaptchaPng = null;
        _cachedAccountTag = string.Empty;
        _lastCloudQuota = null;
    }

    private void ClearCacheIfAccountChanged(string accountTag)
    {
        var safeTag = CdpBrowserSession.SanitizeAccountTag(accountTag);
        if ((!string.IsNullOrEmpty(_cachedAccountTag) && !string.Equals(_cachedAccountTag, safeTag, StringComparison.Ordinal))
            || !string.Equals(_session.ActiveAccountTag, safeTag, StringComparison.Ordinal))
        {
            ClearCache();
        }
    }

    public async Task<Dictionary<string, object?>> GetStatusAsync(CancellationToken ct = default)
    {
        var effectiveCdpUrl = !string.IsNullOrEmpty(_session.ActiveCdpUrl)
            ? _session.ActiveCdpUrl
            : (_session.ConfiguredCdpUrl ?? string.Empty);

        if (!_session.IsConnected || _session.Client is null)
        {
            return new Dictionary<string, object?>
            {
                ["connected"] = false,
                ["state"] = "not_started",
                ["logged_in"] = false,
                ["game_ready"] = false,
                ["cloud_quota"] = CloudQuotaInfo.Empty(),
                ["pool"] = _session.PoolName,
                ["account_tag"] = _session.ActiveAccountTag,
                ["browser_mode"] = _session.IsSharedCdpMode ? "cdp" : "standalone",
                ["cdp_url"] = effectiveCdpUrl,
                ["has_qrcode"] = _lastQrPng is { Length: > 0 },
                ["qrcode_available"] = _lastQrPng is { Length: > 0 },
                ["qrcode_url"] = _lastQrUrl
            };
        }

        try
        {
            var obj = await _session.Client.EvaluateJsonAsync(InspectStateJs, false, ct, TimeSpan.FromSeconds(8))
                .ConfigureAwait(false) as JsonObject;
            var hasLoginIframe = obj?["has_login_iframe"]?.GetValue<bool>() ?? false;

            // 自动探测并同意云原神主文档（Combo SDK 用户协议弹窗）及登录 iframe 内协议弹窗；
            // 若成功点击同意，短暂等待状态水合后重新采集页面状态，确保扫码/登录后立即完成收尾。
            var agreementResult = await TryAcceptAgreementModalAsync(
                _session.Client,
                ct,
                includeLoginIframe: hasLoginIframe).ConfigureAwait(false);
            if (agreementResult.Accepted)
            {
                await Task.Delay(300, ct).ConfigureAwait(false);
                obj = await _session.Client.EvaluateJsonAsync(InspectStateJs, false, ct, TimeSpan.FromSeconds(8))
                    .ConfigureAwait(false) as JsonObject;
                hasLoginIframe = obj?["has_login_iframe"]?.GetValue<bool>() ?? false;
            }

            var state = obj?["state"]?.GetValue<string>() ?? "loading";
            var loggedIn = (obj?["logged_in"]?.GetValue<bool>() ?? false) && !hasLoginIframe && state != "login";

            // 确认已进入真实登录态时立即将米哈游会话 Cookie 提升为持久化 Cookie，
            // 确保 :9223 登录浏览器关闭后 :9222 任务浏览器能够完整继承登录态。
            if (loggedIn)
            {
                try
                {
                    await _session.PersistMihoyoSessionCookiesIfNeededAsync(force: false, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "登录态确认后持久化米哈游会话 Cookie 跳过");
                }
            }
            var walletSnippet = obj?["wallet_snippet"]?.GetValue<string>() ?? string.Empty;
            var walletText = obj?["wallet_text"]?.GetValue<string>() ?? string.Empty;
            var walletRendered = obj?["wallet_rendered"]?.GetValue<bool>() ?? false;
            var freeRaw = obj?["free_raw"]?.GetValue<string>() ?? string.Empty;
            var paidRaw = obj?["paid_raw"]?.GetValue<string>() ?? string.Empty;
            var passRaw = obj?["pass_raw"]?.GetValue<string>() ?? string.Empty;
            var dialogText = obj?["dialog_text"]?.GetValue<string>() ?? string.Empty;

            CloudQuotaInfo cloudQuota;
            if (!loggedIn || state == "login")
            {
                _lastCloudQuota = null;
                cloudQuota = CloudQuotaInfo.Empty();
            }
            else if (state is "signed_in_lobby" or "lobby" or "select_queue")
            {
                var probed = CloudQuotaInfo.ParseFromText(
                    walletSnippet,
                    freeRaw: freeRaw,
                    paidRaw: paidRaw,
                    passRaw: passRaw,
                    walletText: walletText,
                    dialogText: dialogText,
                    walletRendered: walletRendered);
                if (probed.Checked)
                {
                    _lastCloudQuota = probed;
                    cloudQuota = probed;
                    QuotaObserved?.Invoke(probed);
                }
                else
                {
                    cloudQuota = _lastCloudQuota ?? CloudQuotaInfo.Empty();
                }
            }
            else
            {
                // 已进入排队/加载/游戏画面时，优先检测是否出现明确时长不足弹窗，否则保留大厅探测结果
                var dlgQuota = string.IsNullOrWhiteSpace(dialogText)
                    ? CloudQuotaInfo.Empty()
                    : CloudQuotaInfo.ParseFromText(string.Empty, dialogText: dialogText);
                if (dlgQuota.Exhausted)
                {
                    _lastCloudQuota = dlgQuota;
                    cloudQuota = dlgQuota;
                    QuotaObserved?.Invoke(dlgQuota);
                }
                else
                {
                    cloudQuota = _lastCloudQuota ?? CloudQuotaInfo.Empty();
                }
            }

            return new Dictionary<string, object?>
            {
                ["connected"] = true,
                ["url"] = obj?["url"]?.GetValue<string>() ?? string.Empty,
                ["state"] = state,
                ["logged_in"] = loggedIn,
                ["has_login_iframe"] = hasLoginIframe,
                ["game_ready"] = _session.IsGameReady || state == "game_running",
                ["rtc_data_channel_state"] = obj?["rtc_state"]?.GetValue<string>(),
                ["game_data_started"] = obj?["game_data_started"]?.GetValue<bool>(),
                ["sdk_error"] = obj?["sdk_error"]?.GetValue<string>(),
                ["aid"] = obj?["aid"]?.GetValue<string>() ?? string.Empty,
                ["free_minutes"] = cloudQuota.FreeMinutes,
                ["paid_minutes"] = cloudQuota.PaidMinutes,
                ["cloud_quota"] = cloudQuota,
                ["pool"] = _session.PoolName,
                ["account_tag"] = _session.ActiveAccountTag,
                ["browser_mode"] = _session.IsSharedCdpMode ? "cdp" : "standalone",
                ["cdp_url"] = effectiveCdpUrl,
                ["has_qrcode"] = _lastQrPng is { Length: > 0 },
                ["qrcode_available"] = _lastQrPng is { Length: > 0 },
                ["qrcode_url"] = _lastQrUrl,
                ["qrcode_captured_at"] = _lastQrCapturedAt?.ToString("O")
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "查询云原神页面状态失败");
            return new Dictionary<string, object?>
            {
                ["connected"] = _session.IsConnected,
                ["state"] = "unknown",
                ["logged_in"] = false,
                ["game_ready"] = _session.IsGameReady,
                ["cloud_quota"] = _lastCloudQuota ?? CloudQuotaInfo.Empty(),
                ["error"] = ex.Message,
                ["account_tag"] = _session.ActiveAccountTag
            };
        }
    }

    private const string ClickOpenLoginTriggerJs = """
        (() => {
          if (document.querySelector('#mihoyo-login-platform-iframe')) return 'already_open';
          const targets = ['登录', '立即登录', '开始游戏', '进入游戏'];
          for (const kw of targets) {
            for (const el of document.querySelectorAll('button, div, span, a')) {
              const t = (el.textContent || '').trim();
              if (t === kw && el.getClientRects().length) {
                el.click();
                return 'clicked:' + kw;
              }
            }
          }
          return 'not_found';
        })()
        """;

    private const string InspectLoginIframeJs = """
        (() => {
          const visible = el => {
            if (!el) return false;
            const rects = el.getClientRects();
            if (!rects || !rects.length) return false;
            const st = getComputedStyle(el);
            return st.visibility !== 'hidden' && st.display !== 'none' && Number(st.opacity || '1') > 0;
          };
          const rectOf = el => {
            if (!el || !visible(el)) return null;
            const r = el.getBoundingClientRect();
            if (!r || r.width <= 0 || r.height <= 0) return null;
            return { x: r.x, y: r.y, width: r.width, height: r.height };
          };
          const qrImg = Array.from(document.querySelectorAll('img.qr-loaded')).find(visible) || null;
          const qrBtn = Array.from(document.querySelectorAll('div.qr-login-btn')).find(visible)
            || Array.from(document.querySelectorAll('div.qr-login-btn--wrapper')).find(visible)
            || null;
          const qrWrap = Array.from(document.querySelectorAll('div.qr-wrap, .qr-wrap')).find(visible) || null;
          const qrExpired = Array.from(document.querySelectorAll('div.qr-expired, .qr-expired')).some(visible);
          const qrScanned = Array.from(document.querySelectorAll('div, span, p')).some(
            el => visible(el) && (el.textContent || '').trim().includes('扫码成功')
          );
          return {
            href: location.href || '',
            qr_visible: Boolean(qrImg),
            qr_src: qrImg ? (qrImg.getAttribute('src') || qrImg.src || '') : '',
            qr_img_rect: rectOf(qrImg),
            qr_btn_rect: rectOf(qrBtn),
            qr_wrap_rect: rectOf(qrWrap),
            qr_expired: qrExpired,
            qr_scanned: qrScanned
          };
        })()
        """;

    private sealed record LoginIframeSnapshot(
        string Href,
        bool QrVisible,
        string QrSrc,
        (double X, double Y, double Width, double Height)? QrImgRect,
        (double X, double Y, double Width, double Height)? QrBtnRect,
        (double X, double Y, double Width, double Height)? QrWrapRect,
        bool QrExpired,
        bool QrScanned);

    private void ClearQrCache()
    {
        _lastQrPng = null;
        _lastQrUrl = string.Empty;
        _lastQrCapturedAt = null;
    }

    public async Task<Dictionary<string, object?>> OpenLoginAsync(string dataDir, string accountTag = "default", CancellationToken ct = default)
    {
        ClearCacheIfAccountChanged(accountTag);
        await _session.EnsureStartedAsync(dataDir, accountTag, navigateIfNeeded: true, ct).ConfigureAwait(false);
        var cdp = _session.Client!;

        // 若首屏/大厅被用户协议弹窗遮挡，先自动同意后再点击登录触发器
        await TryAcceptAgreementModalAsync(cdp, ct, includeLoginIframe: false).ConfigureAwait(false);

        // 尝试点击页面上的“登录”或“开始游戏”以弹出米哈游通行证登录 iframe
        var action = await cdp.EvaluateJsonAsync(ClickOpenLoginTriggerJs, false, ct).ConfigureAwait(false);
        await Task.Delay(1200, ct).ConfigureAwait(false);
        var status = await GetStatusAsync(ct).ConfigureAwait(false);
        status["open_action"] = action?.GetValue<string>() ?? string.Empty;
        return status;
    }

    public async Task<(byte[] PngBytes, string QrUrl)> CaptureQrCodeAsync(
        string dataDir,
        string accountTag = "default",
        bool forceSwitchTab = true,
        CancellationToken ct = default,
        bool refreshIfExpired = false)
    {
        var openStatus = await OpenLoginAsync(dataDir, accountTag, ct).ConfigureAwait(false);
        if (openStatus.GetValueOrDefault("logged_in") is true)
        {
            ClearQrCache();
            return (Array.Empty<byte>(), string.Empty);
        }

        var cdp = _session.Client!;
        int? contextId = null;
        (double X, double Y, double Width, double Height)? iframeRect = null;
        LoginIframeSnapshot? snapshot = null;

        // 1. 轮询等待登录 iframe 挂载且内部 Vue SPA 渲染出二维码或扫码入口按钮（最多 12 秒）
        var waitIframeDeadline = Environment.TickCount64 + 12_000;
        var nextOpenRetryTick = Environment.TickCount64 + 2_500;
        while (Environment.TickCount64 < waitIframeDeadline)
        {
            ct.ThrowIfCancellationRequested();
            iframeRect = await FindLoginIframeRectAsync(cdp, ct).ConfigureAwait(false);
            if (iframeRect is null)
            {
                await TryAcceptAgreementModalAsync(cdp, ct, includeLoginIframe: false).ConfigureAwait(false);
                if (Environment.TickCount64 >= nextOpenRetryTick)
                {
                    nextOpenRetryTick = Environment.TickCount64 + 2_500;
                    try
                    {
                        await cdp.EvaluateJsonAsync(ClickOpenLoginTriggerJs, false, ct).ConfigureAwait(false);
                    }
                    catch { }
                }
                await Task.Delay(300, ct).ConfigureAwait(false);
                continue;
            }

            (snapshot, contextId) = await InspectLoginIframeWithRetryAsync(cdp, contextId, ct).ConfigureAwait(false);
            if (snapshot is not null
                && ((snapshot.QrVisible && (!string.IsNullOrEmpty(snapshot.QrSrc) || snapshot.QrImgRect is not null))
                    || snapshot.QrBtnRect is not null
                    || snapshot.QrExpired))
            {
                break;
            }

            await TryAcceptAgreementModalAsync(cdp, ct, includeLoginIframe: true).ConfigureAwait(false);
            await Task.Delay(300, ct).ConfigureAwait(false);
        }

        // 2. 若当前停留在短信/密码登录页且存在左上角扫码切换按钮（div.qr-login-btn），
        //    等待弹窗入场动画稳定后使用真实 CDP 鼠标点击其 DOM 实测中心坐标以切换至 #/login/qr（最多重试 3 次）
        if (iframeRect is not null && snapshot is not null && !snapshot.QrVisible && !snapshot.QrExpired
            && forceSwitchTab && snapshot.QrBtnRect is not null)
        {
            var waitQrDeadline = Environment.TickCount64 + 10_000;
            var clickAttempts = 0;
            long nextClickTick = 0;

            // 短暂等待卡片淡入/居中动画稳定，重新读取按钮坐标后再点击
            await Task.Delay(250, ct).ConfigureAwait(false);
            iframeRect = await FindLoginIframeRectAsync(cdp, ct).ConfigureAwait(false) ?? iframeRect;
            (snapshot, contextId) = await InspectLoginIframeWithRetryAsync(cdp, contextId, ct).ConfigureAwait(false);

            while (Environment.TickCount64 < waitQrDeadline)
            {
                ct.ThrowIfCancellationRequested();
                if (snapshot is { QrVisible: true }
                    && (!string.IsNullOrEmpty(snapshot.QrSrc) || snapshot.QrImgRect is not null))
                {
                    break;
                }

                if (iframeRect is not null && snapshot is { QrVisible: false, QrExpired: false, QrBtnRect: { } curBtnRect }
                    && clickAttempts < 3 && Environment.TickCount64 >= nextClickTick)
                {
                    var clickPt = ComputeViewportClickCenter(iframeRect.Value, curBtnRect);
                    if (clickPt is not null)
                    {
                        clickAttempts++;
                        nextClickTick = Environment.TickCount64 + 2_200;
                        await ClickPageAsync(cdp, clickPt.Value.X, clickPt.Value.Y, ct).ConfigureAwait(false);
                    }
                }

                await Task.Delay(250, ct).ConfigureAwait(false);
                iframeRect = await FindLoginIframeRectAsync(cdp, ct).ConfigureAwait(false) ?? iframeRect;
                (snapshot, contextId) = await InspectLoginIframeWithRetryAsync(cdp, contextId, ct).ConfigureAwait(false);
            }
        }
        // 3. 若二维码已过期且请求刷新，点击 div.qr-wrap 中心触发重新生成二维码
        else if (iframeRect is not null && snapshot is { QrExpired: true }
                 && refreshIfExpired && snapshot.QrWrapRect is { } wrapRect)
        {
            var prevSrc = snapshot.QrSrc;
            var clickPt = ComputeViewportClickCenter(iframeRect.Value, wrapRect);
            if (clickPt is not null)
            {
                await ClickPageAsync(cdp, clickPt.Value.X, clickPt.Value.Y, ct).ConfigureAwait(false);
                var waitRefreshDeadline = Environment.TickCount64 + 8_000;
                while (Environment.TickCount64 < waitRefreshDeadline)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    iframeRect = await FindLoginIframeRectAsync(cdp, ct).ConfigureAwait(false) ?? iframeRect;
                    (snapshot, contextId) = await InspectLoginIframeWithRetryAsync(cdp, contextId, ct).ConfigureAwait(false);
                    if (snapshot is { QrVisible: true, QrExpired: false }
                        && ((!string.IsNullOrEmpty(snapshot.QrSrc)
                             && !string.Equals(snapshot.QrSrc, prevSrc, StringComparison.Ordinal))
                            || (string.IsNullOrEmpty(snapshot.QrSrc) && snapshot.QrImgRect is not null)))
                    {
                        break;
                    }
                }
            }
        }

        // 4. 仅从可见的 img.qr-loaded 提取高清二维码 PNG（优先 data:image base64，其次精准裁剪 QR 区域；
        //    绝不把 1920x1080 手机号登录页整页截图伪装成二维码缓存返回）
        byte[]? png = null;
        if (snapshot is { QrVisible: true, QrExpired: false })
        {
            png = TryDecodeDataUrlImage(snapshot.QrSrc);
            if ((png is null || png.Length == 0) && iframeRect is not null)
            {
                var elemRect = snapshot.QrWrapRect ?? snapshot.QrImgRect;
                if (elemRect is not null)
                {
                    var clipRect = ComputeViewportClipRect(iframeRect.Value, elemRect.Value);
                    if (clipRect is not null)
                    {
                        png = await CaptureRegionPngAsync(cdp, clipRect, ct, requireClip: true).ConfigureAwait(false);
                    }
                }
            }
        }

        if (png is null || png.Length == 0)
        {
            ClearQrCache();
            _logger.LogWarning(
                "未能从云原神登录弹窗获取有效二维码 (iframeFound={HasIframe}, qrVisible={QrVisible}, qrExpired={QrExpired}, hasQrBtn={HasQrBtn}, href={Href})",
                iframeRect is not null,
                snapshot?.QrVisible ?? false,
                snapshot?.QrExpired ?? false,
                snapshot?.QrBtnRect is not null,
                snapshot?.Href ?? string.Empty);
            return (Array.Empty<byte>(), string.Empty);
        }

        var decoded = DecodeQrUrl(png);
        _lastQrPng = png;
        _lastQrUrl = decoded;
        _lastQrCapturedAt = DateTimeOffset.UtcNow;
        _cachedAccountTag = CdpBrowserSession.SanitizeAccountTag(accountTag);
        return (png, decoded);
    }

    private static async Task<byte[]> CaptureRegionPngAsync(
        CdpClient cdp,
        (double X, double Y, double Width, double Height)? rect,
        CancellationToken ct,
        bool requireClip = false)
    {
        var hasValidClip = rect is { Width: >= 20, Height: >= 20 };
        if (requireClip && !hasValidClip)
        {
            return Array.Empty<byte>();
        }

        object clipParams = hasValidClip
            ? new
            {
                format = "png",
                fromSurface = true,
                clip = new { x = rect!.Value.X, y = rect.Value.Y, width = rect.Value.Width, height = rect.Value.Height, scale = 1 }
            }
            : new { format = "png", fromSurface = true };

        var res = await cdp.SendAsync("Page.captureScreenshot", clipParams, ct, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        var b64 = res?["data"]?.GetValue<string>()
                  ?? throw new InvalidOperationException("截取登录二维码失败");
        return Convert.FromBase64String(b64);
    }

    private static async Task<(LoginIframeSnapshot? Snapshot, int? ContextId)> InspectLoginIframeWithRetryAsync(
        CdpClient cdp,
        int? existingContextId,
        CancellationToken ct)
    {
        var ctxId = existingContextId;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (ctxId is null)
            {
                ctxId = await TryCreateLoginIframeWorldAsync(cdp, ct).ConfigureAwait(false);
                if (ctxId is null)
                {
                    return (null, null);
                }
            }

            try
            {
                var obj = await cdp.EvaluateJsonAsync(
                    InspectLoginIframeJs,
                    false,
                    ct,
                    TimeSpan.FromSeconds(5),
                    ctxId).ConfigureAwait(false) as JsonObject;
                if (obj is null)
                {
                    return (null, ctxId);
                }

                return (new LoginIframeSnapshot(
                    Href: obj["href"]?.GetValue<string>() ?? string.Empty,
                    QrVisible: obj["qr_visible"]?.GetValue<bool>() ?? false,
                    QrSrc: obj["qr_src"]?.GetValue<string>() ?? string.Empty,
                    QrImgRect: ParseRect(obj["qr_img_rect"] as JsonObject),
                    QrBtnRect: ParseRect(obj["qr_btn_rect"] as JsonObject),
                    QrWrapRect: ParseRect(obj["qr_wrap_rect"] as JsonObject),
                    QrExpired: obj["qr_expired"]?.GetValue<bool>() ?? false,
                    QrScanned: obj["qr_scanned"]?.GetValue<bool>() ?? false), ctxId);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // iframe 可能刚刚导航或重建执行上下文，重置后重试一次
                ctxId = null;
            }
        }

        return (null, null);
    }

    private static async Task<int?> TryCreateLoginIframeWorldAsync(CdpClient cdp, CancellationToken ct)
    {
        try
        {
            var tree = await cdp.SendAsync("Page.getFrameTree", null, ct, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var frameId = FindLoginFrameIdFromFrameTree(tree);
            if (string.IsNullOrEmpty(frameId))
            {
                return null;
            }

            var world = await cdp.SendAsync("Page.createIsolatedWorld", new
            {
                frameId,
                worldName = "bgi_login_qr"
            }, ct, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            return world?["executionContextId"]?.GetValue<int>();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal static string? FindLoginFrameIdFromFrameTree(JsonNode? frameTreeResponse)
    {
        if (frameTreeResponse is null) return null;
        var root = frameTreeResponse["frameTree"] ?? frameTreeResponse;
        return FindLoginFrameIdRecursive(root, isRoot: true);
    }

    private static string? FindLoginFrameIdRecursive(JsonNode? node, bool isRoot)
    {
        if (node is not JsonObject obj) return null;
        if (!isRoot && obj["frame"] is JsonObject frame)
        {
            var id = frame["id"]?.GetValue<string>() ?? string.Empty;
            var name = frame["name"]?.GetValue<string>() ?? string.Empty;
            var url = frame["url"]?.GetValue<string>() ?? string.Empty;
            if (!string.IsNullOrEmpty(id) && IsMihoyoLoginFrame(name, url))
            {
                return id;
            }
        }

        if (obj["childFrames"] is JsonArray children)
        {
            foreach (var child in children)
            {
                var found = FindLoginFrameIdRecursive(child, isRoot: false);
                if (!string.IsNullOrEmpty(found))
                {
                    return found;
                }
            }
        }

        return null;
    }

    private static bool IsMihoyoLoginFrame(string name, string url)
    {
        if (string.Equals(name, "mihoyo-login-platform-iframe", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrEmpty(url)) return false;
        return url.Contains("user.mihoyo.com", StringComparison.OrdinalIgnoreCase)
               || url.Contains("account.mihoyo.com", StringComparison.OrdinalIgnoreCase)
               || url.Contains("passport.mihoyo.com", StringComparison.OrdinalIgnoreCase)
               || url.Contains("passport-api", StringComparison.OrdinalIgnoreCase)
               || (url.Contains("mihoyo.com", StringComparison.OrdinalIgnoreCase)
                   && url.Contains("login", StringComparison.OrdinalIgnoreCase));
    }

    internal static byte[]? TryDecodeDataUrlImage(string? src)
    {
        if (string.IsNullOrWhiteSpace(src)) return null;
        var trimmed = src.Trim();
        if (!trimmed.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var commaIdx = trimmed.IndexOf(',');
        if (commaIdx <= 0 || commaIdx >= trimmed.Length - 1)
        {
            return null;
        }

        var header = trimmed.Substring(0, commaIdx);
        if (!header.Contains(";base64", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            var bytes = Convert.FromBase64String(trimmed.Substring(commaIdx + 1).Trim());
            return bytes.Length > 0 ? bytes : null;
        }
        catch
        {
            return null;
        }
    }

    internal static (double X, double Y)? ComputeViewportClickCenter(
        (double X, double Y, double Width, double Height) iframeRect,
        (double X, double Y, double Width, double Height) elemRect)
    {
        if (elemRect.Width <= 0 || elemRect.Height <= 0)
        {
            return null;
        }

        return (
            iframeRect.X + elemRect.X + elemRect.Width / 2.0,
            iframeRect.Y + elemRect.Y + elemRect.Height / 2.0
        );
    }

    internal static (double X, double Y, double Width, double Height)? ComputeViewportClipRect(
        (double X, double Y, double Width, double Height) iframeRect,
        (double X, double Y, double Width, double Height) elemRect)
    {
        if (elemRect.Width < 20 || elemRect.Height < 20)
        {
            return null;
        }

        return (
            Math.Max(0, iframeRect.X + elemRect.X),
            Math.Max(0, iframeRect.Y + elemRect.Y),
            elemRect.Width,
            elemRect.Height
        );
    }

    private static (double X, double Y, double Width, double Height)? ParseRect(JsonObject? obj)
    {
        if (obj is null) return null;
        var w = obj["width"]?.GetValue<double>() ?? 0;
        var h = obj["height"]?.GetValue<double>() ?? 0;
        if (w <= 0 || h <= 0) return null;
        return (
            obj["x"]?.GetValue<double>() ?? 0,
            obj["y"]?.GetValue<double>() ?? 0,
            w,
            h
        );
    }

    public (byte[]? PngBytes, string QrUrl) GetCachedQrCode()
    {
        if (!string.IsNullOrEmpty(_cachedAccountTag)
            && !string.Equals(_cachedAccountTag, _session.ActiveAccountTag, StringComparison.Ordinal))
        {
            ClearCache();
        }
        return (_lastQrPng, _lastQrUrl);
    }

    public async Task<Dictionary<string, object?>> EnterGameAsync(
        string dataDir,
        string accountTag = "default",
        int waitTimeoutSec = 120,
        CancellationToken ct = default)
    {
        ClearCacheIfAccountChanged(accountTag);
        await _session.EnsureStartedAsync(dataDir, accountTag, navigateIfNeeded: true, ct).ConfigureAwait(false);
        await _session.EnsureInputBridgeAsync(ct).ConfigureAwait(false);
        var cdp = _session.Client!;

        const string clickEnterJs = """
            (() => {
              const guideClose = document.querySelector('div.guide-close-btn__x');
              if (guideClose && guideClose.getClientRects().length) {
                guideClose.click();
              }
              const keywords = ['进入游戏', '开始游戏', '确认进入', '普通队列', '继续排队', '重新连接'];
              for (const kw of keywords) {
                for (const el of document.querySelectorAll('button, div, span')) {
                  if (el.closest && el.closest('.user-agreement-dialog, .user-agreement-refuse-dialog')) continue;
                  const t = (el.textContent || '').trim();
                  if (t === kw && el.getClientRects().length) {
                    el.click();
                    return kw;
                  }
                }
              }
              return '';
            })()
            """;

        var timeoutMs = Math.Max(5, waitTimeoutSec) * 1000L;
        var deadline = Environment.TickCount64 + timeoutMs;
        var hydrationTracker = new EnterGameHydrationTracker(timeoutMs);
        var enterStartTick = Environment.TickCount64;
        string lastClicked = string.Empty;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await _session.RefreshSdkStatusAsync(ct).ConfigureAwait(false);
            var st = await GetStatusAsync(ct).ConfigureAwait(false);
            var state = st["state"]?.ToString() ?? string.Empty;
            var loggedIn = st.GetValueOrDefault("logged_in") is true;

            if (st.GetValueOrDefault("cloud_quota") is CloudQuotaInfo quota && quota.Exhausted)
            {
                _logger.LogWarning("云原神检测到无畅玩卡且可用时长为 0，提前终止进入游戏: {Summary}", quota.RawSummary);
                st["clicked"] = lastClicked;
                st["exhausted"] = true;
                st["last_result"] = "no_playtime";
                st["message"] = CloudQuotaInfo.NoPlaytimeErrorMessage;
                return st;
            }

            if (st["game_ready"] is true || state == "game_running")
            {
                await TryAcceptAgreementModalAsync(cdp, ct, includeLoginIframe: false).ConfigureAwait(false);
                await TryDismissCloudOverlaysAsync(cdp, ct, includeLoadingBtn: false).ConfigureAwait(false);
                st["clicked"] = lastClicked;
                return st;
            }

            if (state == "game_loading")
            {
                await TryDismissCloudOverlaysAsync(cdp, ct, includeLoadingBtn: true).ConfigureAwait(false);
            }

            var elapsedSinceNavMs = _session.LastNavigatedTickMs != long.MinValue
                ? _session.ElapsedSinceNavigationMs
                : Math.Max(0, Environment.TickCount64 - enterStartTick);

            var action = hydrationTracker.Evaluate(state, loggedIn, elapsedSinceNavMs);
            if (action == EnterGameHydrationAction.CheckAuthCookiesForLogin)
            {
                var hasAuthCookies = await _session.HasMihoyoAuthCookiesAsync(ct).ConfigureAwait(false);
                if (hasAuthCookies && !hydrationTracker.ReloadAttempted)
                {
                    _logger.LogInformation(
                        "云原神首次加载出现登录弹窗但检测到已持久化米哈游认证 Cookie，执行一次页面刷新以重新水合登录态...");
                    hydrationTracker.MarkReloaded();
                    await _session.ReloadAsync(ct).ConfigureAwait(false);
                    await Task.Delay(2000, ct).ConfigureAwait(false);
                    continue;
                }
                action = EnterGameHydrationAction.AbortLoginRequired;
            }

            if (action == EnterGameHydrationAction.AbortLoginRequired)
            {
                st["clicked"] = lastClicked;
                st["message"] = "当前处于未登录状态，请先完成米游社扫码或短信登录";
                return st;
            }

            if (action == EnterGameHydrationAction.ClickEnter)
            {
                var clicked = (await cdp.EvaluateJsonAsync(clickEnterJs, false, ct).ConfigureAwait(false))?.GetValue<string>() ?? string.Empty;
                if (!string.IsNullOrEmpty(clicked))
                {
                    lastClicked = clicked;
                    if (!loggedIn && state == "lobby")
                    {
                        hydrationTracker.MarkUnhydratedLobbyClicked();
                    }
                    _logger.LogInformation("云原神自动点击按钮: {Button}", clicked);
                }
            }

            await Task.Delay(2000, ct).ConfigureAwait(false);
        }

        var finalSt = await GetStatusAsync(ct).ConfigureAwait(false);
        finalSt["clicked"] = lastClicked;
        finalSt["timeout"] = true;
        return finalSt;
    }

    public async Task<Dictionary<string, object?>> InteractAtPointAsync(
        string action,
        double x,
        double y,
        double? endX = null,
        double? endY = null,
        CancellationToken ct = default)
    {
        var cdp = _session.Client ?? throw new InvalidOperationException("浏览器尚未连接");
        switch (action.ToLowerInvariant())
        {
            case "click":
                await ClickPageAsync(cdp, x, y, ct).ConfigureAwait(false);
                break;
            case "drag":
                await DragPageAsync(cdp, x, y, endX ?? x, endY ?? y, ct).ConfigureAwait(false);
                break;
            case "refresh":
                await cdp.SendAsync("Page.reload", new { ignoreCache = false }, ct).ConfigureAwait(false);
                break;
            default:
                throw new ArgumentException($"不支持的交互动作: {action}");
        }

        await Task.Delay(400, ct).ConfigureAwait(false);
        _lastCaptchaPng = await _session.CaptureScreenshotBytesAsync("png", 90, ct).ConfigureAwait(false);
        _cachedAccountTag = _session.ActiveAccountTag;
        return await GetStatusAsync(ct).ConfigureAwait(false);
    }

    public bool HasCaptchaImage => _lastCaptchaPng is { Length: > 0 };

    public async Task<byte[]> CaptureCaptchaImageAsync(CancellationToken ct = default)
    {
        var png = await _session.CaptureScreenshotBytesAsync("png", 90, ct).ConfigureAwait(false);
        _lastCaptchaPng = png;
        _cachedAccountTag = _session.ActiveAccountTag;
        return png;
    }

    public async Task TypeTextIntoActiveElementAsync(string text, CancellationToken ct = default)
    {
        var cdp = _session.Client ?? throw new InvalidOperationException("浏览器尚未连接");
        await cdp.SendAsync("Input.insertText", new { text }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 自动探测并同意云原神主文档（<c>ys.mihoyo.com/cloud</c>）及可选登录 iframe（<c>#mihoyo-login-platform-iframe</c>）
    /// 中的用户协议 / 隐私政策 / 服务使用须知弹窗。
    /// 支持滚动阅读区、幂等勾选复选框、识别倒计时/禁用态，并通过真实 CDP 鼠标点击确认按钮。
    /// </summary>
    public Task<AgreementAcceptanceResult> TryAcceptAgreementModalAsync(
        CdpClient cdp,
        CancellationToken ct = default,
        bool includeLoginIframe = true)
        => TryAcceptAgreementModalCoreAsync(cdp, _logger, ct, includeLoginIframe, nonBlocking: false);

    /// <summary>
    /// 供后台状态轮询使用的轻量入口：仅检查主文档用户协议弹窗（捕获进房后经 WebRTC 触发的 Combo SDK 协议弹窗），
    /// 若已有前台协议处理在进行则立即跳过而不排队阻塞。
    /// </summary>
    internal static Task<AgreementAcceptanceResult> TryAcceptMainPageAgreementModalAsync(
        CdpClient cdp,
        ILogger logger,
        CancellationToken ct = default)
        => TryAcceptAgreementModalCoreAsync(cdp, logger, ct, includeLoginIframe: false, nonBlocking: true);

    /// <summary>
    /// 自动探测并清理云原神侧边栏引导全屏遮罩（<c>.game-menu-setting-guide</c> 3 步引导）、
    /// 收藏引导关闭按钮（<c>div.guide-close-btn__x</c>）、加载就绪开始按钮（<c>.game-loading__btn</c>）
    /// 及安全的「我知道了」通知浮层，使用真实 CDP 鼠标点击直至遮罩消失（最多 5 步）。
    /// </summary>
    public Task<CloudOverlayDismissResult> TryDismissCloudOverlaysAsync(
        CdpClient cdp,
        CancellationToken ct = default,
        bool includeLoadingBtn = false)
        => TryDismissCloudOverlaysCoreAsync(cdp, _logger, ct, includeLoadingBtn, nonBlocking: false);

    /// <summary>
    /// 供后台状态轮询使用的非阻塞遮罩清理入口，防止进流后延迟弹出的全屏引导遮罩遮挡 BetterGI 截屏识别。
    /// </summary>
    internal static Task<CloudOverlayDismissResult> TryDismissCloudOverlaysBackgroundAsync(
        CdpClient cdp,
        ILogger logger,
        CancellationToken ct = default)
        => TryDismissCloudOverlaysCoreAsync(cdp, logger, ct, includeLoadingBtn: false, nonBlocking: true);

    private static async Task<CloudOverlayDismissResult> TryDismissCloudOverlaysCoreAsync(
        CdpClient cdp,
        ILogger logger,
        CancellationToken ct,
        bool includeLoadingBtn,
        bool nonBlocking)
    {
        var empty = new CloudOverlayDismissResult(false, 0, string.Empty, string.Empty);
        if (cdp is null || !cdp.IsConnected)
        {
            return empty;
        }

        var acquired = nonBlocking
            ? await OverlayDismissGate.WaitAsync(0, ct).ConfigureAwait(false)
            : await OverlayDismissGate.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        if (!acquired)
        {
            return empty;
        }

        try
        {
            const int maxSteps = 5;
            var js = BuildInspectCloudOverlayInvocation(includeLoadingBtn);
            var anyFound = false;
            var dismissedCount = 0;
            var lastKind = string.Empty;
            var lastLabel = string.Empty;

            for (var step = 1; step <= maxSteps; step++)
            {
                var raw = await cdp.EvaluateJsonAsync(js, false, ct, TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false) as JsonObject;
                var probe = ParseCloudOverlayProbe(raw);
                if (!ShouldClickCloudOverlayProbe(probe))
                {
                    break;
                }

                anyFound = true;
                var clickPt = ComputeViewportClickCenter(
                    (0, 0, CdpBrowserSession.TargetWidth, CdpBrowserSession.TargetHeight),
                    probe.ClickRect!.Value);
                if (clickPt is null)
                {
                    break;
                }

                await ClickPageAsync(cdp, clickPt.Value.X, clickPt.Value.Y, ct).ConfigureAwait(false);
                dismissedCount++;
                lastKind = probe.Kind;
                lastLabel = probe.Label;
                logger.LogInformation(
                    "云原神自动关闭引导/提示遮罩: kind={Kind}, label={Label} (step={Step})",
                    probe.Kind, probe.Label, step);

                await Task.Delay(220, ct).ConfigureAwait(false);
            }

            return new CloudOverlayDismissResult(anyFound, dismissedCount, lastKind, lastLabel);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "检测/关闭云原神引导遮罩时发生异常（已跳过）");
            return empty;
        }
        finally
        {
            OverlayDismissGate.Release();
        }
    }

    private static async Task<AgreementAcceptanceResult> TryAcceptAgreementModalCoreAsync(
        CdpClient cdp,
        ILogger logger,
        CancellationToken ct,
        bool includeLoginIframe,
        bool nonBlocking)
    {
        var empty = new AgreementAcceptanceResult(false, false, string.Empty, string.Empty, string.Empty, string.Empty, false, false);
        if (cdp is null || !cdp.IsConnected)
        {
            return empty;
        }

        var acquired = nonBlocking
            ? await AgreementAcceptGate.WaitAsync(0, ct).ConfigureAwait(false)
            : await AgreementAcceptGate.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        if (!acquired)
        {
            return empty;
        }

        try
        {
            var anyAccepted = false;
            AgreementAcceptanceResult lastResult = empty;

            // 最多处理 2 轮（例如误触拒绝后的 user-agreement-refuse-dialog 点击「重新阅读」后立即继续点击主协议弹窗的「接受」）
            for (var round = 0; round < 2; round++)
            {
                var mainRes = await TryAcceptInMainDocumentAsync(cdp, logger, ct).ConfigureAwait(false);
                if (mainRes.Found)
                {
                    lastResult = mainRes;
                    if (mainRes.Accepted)
                    {
                        anyAccepted = true;
                        await Task.Delay(250, ct).ConfigureAwait(false);
                        continue;
                    }
                    break;
                }

                if (includeLoginIframe)
                {
                    var iframeRes = await TryAcceptInLoginIframeAsync(cdp, logger, ct).ConfigureAwait(false);
                    if (iframeRes.Found)
                    {
                        lastResult = iframeRes;
                        if (iframeRes.Accepted)
                        {
                            anyAccepted = true;
                            await Task.Delay(250, ct).ConfigureAwait(false);
                            continue;
                        }
                        break;
                    }
                }

                break;
            }

            return anyAccepted && !lastResult.Accepted
                ? lastResult with { Accepted = true }
                : lastResult;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "检测/自动同意云原神用户协议弹窗时发生异常（已跳过）");
            return empty;
        }
        finally
        {
            AgreementAcceptGate.Release();
        }
    }

    private static async Task<AgreementAcceptanceResult> TryAcceptInMainDocumentAsync(
        CdpClient cdp,
        ILogger logger,
        CancellationToken ct)
    {
        var js = BuildInspectAgreementModalInvocation(isLoginIframe: false);
        var raw = await cdp.EvaluateJsonAsync(js, false, ct, TimeSpan.FromSeconds(5)).ConfigureAwait(false) as JsonObject;
        var probe = ParseAgreementModalProbe(raw);
        if (!probe.Found)
        {
            return new AgreementAcceptanceResult(false, false, "main", string.Empty, string.Empty, string.Empty, false, false);
        }

        // 若刚刚完成了滚动或勾选复选框，短暂等待 Vue/React 更新按钮可用态与坐标后再重新探测一次
        if (probe.Scrolled || probe.CheckboxClicked)
        {
            await Task.Delay(150, ct).ConfigureAwait(false);
            raw = await cdp.EvaluateJsonAsync(js, false, ct, TimeSpan.FromSeconds(5)).ConfigureAwait(false) as JsonObject;
            var settled = ParseAgreementModalProbe(raw);
            if (!settled.Found)
            {
                return new AgreementAcceptanceResult(true, true, "main", probe.Kind, probe.ButtonText, probe.Title, false, false);
            }
            probe = settled;
        }

        if (!ShouldClickAgreementProbe(probe))
        {
            logger.LogDebug(
                "检测到云原神主文档协议弹窗暂不可点击 (kind={Kind}, button={Button}, disabled={Disabled}, countdown={Countdown})",
                probe.Kind, probe.ButtonText, probe.Disabled, probe.Countdown);
            return new AgreementAcceptanceResult(true, false, "main", probe.Kind, probe.ButtonText, probe.Title, probe.Countdown, probe.Disabled);
        }

        var clickPt = ComputeViewportClickCenter((0, 0, CdpBrowserSession.TargetWidth, CdpBrowserSession.TargetHeight), probe.ButtonRect!.Value);
        if (clickPt is null)
        {
            return new AgreementAcceptanceResult(true, false, "main", probe.Kind, probe.ButtonText, probe.Title, false, false);
        }

        await ClickPageAsync(cdp, clickPt.Value.X, clickPt.Value.Y, ct).ConfigureAwait(false);
        logger.LogInformation(
            "云原神自动同意用户协议弹窗: scope=main, kind={Kind}, button={Button}, title={Title}",
            probe.Kind, probe.ButtonText, probe.Title);
        return new AgreementAcceptanceResult(true, true, "main", probe.Kind, probe.ButtonText, probe.Title, false, false);
    }

    private static async Task<AgreementAcceptanceResult> TryAcceptInLoginIframeAsync(
        CdpClient cdp,
        ILogger logger,
        CancellationToken ct)
    {
        var empty = new AgreementAcceptanceResult(false, false, "login_iframe", string.Empty, string.Empty, string.Empty, false, false);
        var iframeRect = await FindLoginIframeRectAsync(cdp, ct).ConfigureAwait(false);
        if (iframeRect is null)
        {
            return empty;
        }

        var ctxId = await TryCreateLoginIframeWorldAsync(cdp, ct).ConfigureAwait(false);
        if (ctxId is null)
        {
            return empty;
        }

        var js = BuildInspectAgreementModalInvocation(isLoginIframe: true);
        var raw = await cdp.EvaluateJsonAsync(js, false, ct, TimeSpan.FromSeconds(5), ctxId).ConfigureAwait(false) as JsonObject;
        var probe = ParseAgreementModalProbe(raw);
        if (!probe.Found)
        {
            return empty;
        }

        if (probe.Scrolled || probe.CheckboxClicked)
        {
            await Task.Delay(150, ct).ConfigureAwait(false);
            iframeRect = await FindLoginIframeRectAsync(cdp, ct).ConfigureAwait(false) ?? iframeRect;
            raw = await cdp.EvaluateJsonAsync(js, false, ct, TimeSpan.FromSeconds(5), ctxId).ConfigureAwait(false) as JsonObject;
            var settled = ParseAgreementModalProbe(raw);
            if (!settled.Found)
            {
                return new AgreementAcceptanceResult(true, true, "login_iframe", probe.Kind, probe.ButtonText, probe.Title, false, false);
            }
            probe = settled;
        }

        if (!ShouldClickAgreementProbe(probe))
        {
            logger.LogDebug(
                "检测到登录 iframe 协议弹窗暂不可点击 (kind={Kind}, button={Button}, disabled={Disabled}, countdown={Countdown})",
                probe.Kind, probe.ButtonText, probe.Disabled, probe.Countdown);
            return new AgreementAcceptanceResult(true, false, "login_iframe", probe.Kind, probe.ButtonText, probe.Title, probe.Countdown, probe.Disabled);
        }

        var clickPt = ComputeViewportClickCenter(iframeRect.Value, probe.ButtonRect!.Value);
        if (clickPt is null)
        {
            return new AgreementAcceptanceResult(true, false, "login_iframe", probe.Kind, probe.ButtonText, probe.Title, false, false);
        }

        await ClickPageAsync(cdp, clickPt.Value.X, clickPt.Value.Y, ct).ConfigureAwait(false);
        logger.LogInformation(
            "云原神自动同意用户协议弹窗: scope=login_iframe, kind={Kind}, button={Button}, title={Title}",
            probe.Kind, probe.ButtonText, probe.Title);
        return new AgreementAcceptanceResult(true, true, "login_iframe", probe.Kind, probe.ButtonText, probe.Title, false, false);
    }

    private static async Task<(double X, double Y, double Width, double Height)?> FindLoginIframeRectAsync(
        CdpClient cdp,
        CancellationToken ct)
    {
        const string js = """
            (() => {
              const el = document.querySelector('#mihoyo-login-platform-iframe')
                || document.querySelector('iframe[src*="user.mihoyo.com"]')
                || document.querySelector('iframe[src*="account.mihoyo.com"]')
                || document.querySelector('iframe[src*="passport.mihoyo.com"]')
                || document.querySelector('iframe[src*="mihoyo.com"][src*="login"]')
                || document.querySelector('[class*="login-modal"], [class*="login-dialog"]');
              if (!el) return null;
              const r = el.getBoundingClientRect();
              if (!r || r.width < 100 || r.height < 100) return null;
              return { x: r.x, y: r.y, width: r.width, height: r.height };
            })()
            """;
        var obj = await cdp.EvaluateJsonAsync(js, false, ct).ConfigureAwait(false) as JsonObject;
        if (obj is null) return null;
        return (
            obj["x"]?.GetValue<double>() ?? 0,
            obj["y"]?.GetValue<double>() ?? 0,
            obj["width"]?.GetValue<double>() ?? 0,
            obj["height"]?.GetValue<double>() ?? 0
        );
    }

    public static async Task ClickPageAsync(CdpClient cdp, double x, double y, CancellationToken ct)
    {
        await cdp.SendAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y }, ct).ConfigureAwait(false);
        await cdp.SendAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button = "left", clickCount = 1 }, ct).ConfigureAwait(false);
        await Task.Delay(50, ct).ConfigureAwait(false);
        await cdp.SendAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button = "left", clickCount = 1 }, ct).ConfigureAwait(false);
    }

    public static async Task DragPageAsync(CdpClient cdp, double sx, double sy, double ex, double ey, CancellationToken ct)
    {
        await cdp.SendAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x = sx, y = sy }, ct).ConfigureAwait(false);
        await cdp.SendAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x = sx, y = sy, button = "left", clickCount = 1 }, ct).ConfigureAwait(false);
        const int steps = 16;
        for (int i = 1; i <= steps; i++)
        {
            var ratio = (double)i / steps;
            var cx = sx + (ex - sx) * ratio;
            var cy = sy + (ey - sy) * ratio;
            await cdp.SendAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x = cx, y = cy, buttons = 1 }, ct).ConfigureAwait(false);
            await Task.Delay(18, ct).ConfigureAwait(false);
        }
        await cdp.SendAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x = ex, y = ey, button = "left", clickCount = 1 }, ct).ConfigureAwait(false);
    }

    public static string DecodeQrUrl(byte[] pngBytes)
    {
        if (pngBytes is null || pngBytes.Length == 0) return string.Empty;
        try
        {
            using var img = Cv2.ImDecode(pngBytes, ImreadModes.Grayscale);
            if (img.Empty()) return string.Empty;
            using var detector = new QRCodeDetector();

            // 米哈游登录页生成的 img.qr-loaded 原图无白色静区（quiet zone），OpenCV 需先补白边才能稳定解码
            var pad = Math.Max(10, Math.Min(img.Rows, img.Cols) / 10);
            using var padded = new Mat();
            Cv2.CopyMakeBorder(img, padded, pad, pad, pad, pad, BorderTypes.Constant, Scalar.White);
            var decoded = detector.DetectAndDecode(padded, out _);
            if (!string.IsNullOrEmpty(decoded))
            {
                return decoded;
            }

            return detector.DetectAndDecode(img, out _) ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}

public enum EnterGameHydrationAction
{
    Proceed,
    WaitHydration,
    ClickEnter,
    CheckAuthCookiesForLogin,
    AbortLoginRequired
}

/// <summary>
/// 云原神任务启动阶段 SPA 登录态水合状态机：
/// - 刚导航至 <c>ys.mihoyo.com/cloud</c> 时，避免在用户信息尚未水合前盲点未登录大厅的“开始游戏”按钮触发误弹登录框；
/// - 出现瞬态 <c>login</c> iframe 时要求满足最短水合宽限与连续确认次数，并在持有已持久化米哈游认证 Cookie 时允许一次页面刷新恢复。
/// </summary>
public sealed class EnterGameHydrationTracker
{
    public const long DefaultUnhydratedLobbyGraceMs = 8_000;
    public const long DefaultLoginConfirmMinElapsedMs = 6_000;
    public const int DefaultLoginConfirmMinSamples = 3;

    private readonly long _unhydratedLobbyGraceMs;
    private readonly long _loginConfirmMinElapsedMs;
    private readonly int _loginConfirmMinSamples;
    private int _consecutiveLoginCount;

    public EnterGameHydrationTracker(
        long waitTimeoutMs = 120_000,
        long? unhydratedLobbyGraceMs = null,
        long? loginConfirmMinElapsedMs = null,
        int loginConfirmMinSamples = DefaultLoginConfirmMinSamples)
    {
        var boundedTimeout = Math.Max(5_000, waitTimeoutMs);
        _unhydratedLobbyGraceMs = unhydratedLobbyGraceMs
            ?? Math.Min(DefaultUnhydratedLobbyGraceMs, Math.Max(2_000, boundedTimeout / 3));
        _loginConfirmMinElapsedMs = loginConfirmMinElapsedMs
            ?? Math.Min(DefaultLoginConfirmMinElapsedMs, Math.Max(2_000, boundedTimeout / 3));
        _loginConfirmMinSamples = Math.Max(1, loginConfirmMinSamples);
    }

    public bool ReloadAttempted { get; private set; }
    public bool UnhydratedLobbyClicked { get; private set; }
    public int ConsecutiveLoginCount => _consecutiveLoginCount;

    public void MarkReloaded()
    {
        ReloadAttempted = true;
        _consecutiveLoginCount = 0;
        UnhydratedLobbyClicked = false;
    }

    public void MarkUnhydratedLobbyClicked()
    {
        UnhydratedLobbyClicked = true;
    }

    public EnterGameHydrationAction Evaluate(string state, bool loggedIn, long elapsedSinceNavMs)
    {
        if (loggedIn)
        {
            _consecutiveLoginCount = 0;
            return state is "signed_in_lobby" or "lobby" or "select_queue" or "disconnected"
                ? EnterGameHydrationAction.ClickEnter
                : EnterGameHydrationAction.Proceed;
        }

        if (state == "login")
        {
            _consecutiveLoginCount++;
            if (_consecutiveLoginCount < _loginConfirmMinSamples || elapsedSinceNavMs < _loginConfirmMinElapsedMs)
            {
                return EnterGameHydrationAction.WaitHydration;
            }
            return ReloadAttempted
                ? EnterGameHydrationAction.AbortLoginRequired
                : EnterGameHydrationAction.CheckAuthCookiesForLogin;
        }

        _consecutiveLoginCount = 0;

        if (state == "lobby")
        {
            if (elapsedSinceNavMs < _unhydratedLobbyGraceMs)
            {
                return EnterGameHydrationAction.WaitHydration;
            }
            return UnhydratedLobbyClicked
                ? EnterGameHydrationAction.WaitHydration
                : EnterGameHydrationAction.ClickEnter;
        }

        if (state == "disconnected")
        {
            return EnterGameHydrationAction.ClickEnter;
        }

        return EnterGameHydrationAction.WaitHydration;
    }
}
