import { BasicButton, Locale } from './runtime/ui_components/index.js';

Locale.register('zh-TW', 'ticTacToe', {
    title: '\u4e95\u5b57\u904a\u6232', board: '\u68cb\u76e4', turn: '\u8f2a\u5230 {player}',
    win: '{player} \u7372\u52dd', draw: '\u5e73\u624b', score: '{player} \u52dd\u5834',
    cell: '\u7b2c {n} \u683c', empty: '\u7a7a\u683c',
    restart: '\u91cd\u65b0\u958b\u59cb'
});
const t = (key, params) => Locale.t(`ticTacToe.${key}`, params);
const get = id => document.getElementById(id);
const response = await fetch('./site.json');
if (!response.ok) throw new Error('Missing game metadata');
const { title } = await response.json();
document.title = `${title} | ${t('title')}`;
get('project').textContent = title;
get('heading').textContent = t('title');
get('board').setAttribute('aria-label', t('board'));
get('label-draw').textContent = t('draw');
for (const player of ['X', 'O']) get(`label-${player.toLowerCase()}`).textContent = t('score', { player });

const lines = [[0,1,2], [3,4,5], [6,7,8], [0,3,6], [1,4,7], [2,5,8], [0,4,8], [2,4,6]];
const score = { X: 0, O: 0, draw: 0 };
let board, player, winning, over;
const cells = Array.from({ length: 9 }, (_, i) => {
    const component = new BasicButton({ type: 'plain', showIcon: false, onClick: () => play(i) });
    component.mount(get('board'));
    component.button.dataset.cell = i;
    return component;
});
const restart = new BasicButton({ type: 'reset', customLabel: t('restart'), onClick: newRound });
restart.mount(get('reset'));

function render() {
    cells.forEach((component, i) => {
        const value = board[i];
        component.button.querySelector('.basic-btn__label').textContent = value;
        component.button.setAttribute('aria-label', `${t('cell', { n: i + 1 })}: ${value || t('empty')}`);
        component.button.dataset.mark = value;
        component.button.classList.toggle('winning', winning.includes(i));
        component.setDisabled(over || value !== '');
    });
    for (const [key, count] of Object.entries(score)) get(`score-${key.toLowerCase()}`).textContent = count;
}
function play(index) {
    if (over || board[index]) return;
    board[index] = player;
    winning = lines.find(line => line.every(i => board[i] === player)) ?? [];
    if (winning.length) {
        score[player]++;
        over = true;
        get('status').textContent = t('win', { player });
    } else if (board.every(Boolean)) {
        score.draw++;
        over = true;
        get('status').textContent = t('draw');
    } else {
        player = player === 'X' ? 'O' : 'X';
        get('status').textContent = t('turn', { player });
    }
    render();
}
function newRound() {
    board = Array(9).fill('');
    player = 'X';
    winning = [];
    over = false;
    get('status').textContent = t('turn', { player });
    render();
}
newRound();
window.addEventListener('pagehide', event => {
    if (event.persisted) return;
    cells.forEach(component => component.destroy());
    restart.destroy();
});
